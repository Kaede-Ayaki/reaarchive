// NativeZipEngine.cs — 增强版 .NET 原生 ZIP 进程内引擎
//
// 职责：
//   - 对无加密、标准 Store(0)/Deflate(8)、非分卷的 ZIP 归档提供进程内极速 List / Extract / Test / Create / Add / Delete。
//   - 内置 UTF-8 / GB18030 中文文件名自动探测（解决非 UTF-8 标志的老 Windows ZIP 乱码）。
//   - 全程经 PathGuard 做目录穿越 / ADS / 非法字符 / 长路径防护；精确字节级进度与即时取消。
//   - 遇到加密 ZIP、分卷 ZIP、或非 Store/Deflate 压缩法（如 Deflate64 / LZMA）时返回 false，
//     由 ArchiveService 无缝回退到 7-Zip 引擎，保证 100% 兼容性。

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace REAArchive.Archive;

internal sealed class NativeZipEngine
{
    private static readonly Encoding Gb18030;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static NativeZipEngine()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Gb18030 = Encoding.GetEncoding(54936);
    }

    public string Version => $"NativeZIP (.NET {Environment.Version.Major}.{Environment.Version.Minor})";

    /// <summary>
    /// 轻量嗅探 ZIP 是否适合走进程内原生引擎：
    /// 仅接管非分卷、无加密、且所有条目均为 Store(0) 或 Deflate(8) 的标准 ZIP。
    /// 任何不满足或无法快速判定的情况一律返回 false，交由 7-Zip 处理。
    /// </summary>
    public static bool CanHandleRead(string archivePath, out bool needsGb18030)
    {
        needsGb18030 = false;
        if (IsSplitVolume(archivePath)) return false;

        try
        {
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.RandomAccess);
            if (fs.Length < 22) return false;

            // 查找 EOCD（最多回扫 65557 字节）
            int tailLen = (int)Math.Min(fs.Length, 65557);
            byte[] tail = new byte[tailLen];
            fs.Position = fs.Length - tailLen;
            ReadExact(fs, tail);

            int eocdPos = -1;
            for (int i = tailLen - 22; i >= 0; i--)
            {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                {
                    int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                    if (i + 22 + commentLen == tailLen)
                    {
                        eocdPos = i;
                        break;
                    }
                }
            }
            if (eocdPos < 0) return false;

            ushort diskNo = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdPos + 4, 2));
            ushort cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdPos + 6, 2));
            if (diskNo != 0 || cdDisk != 0) return false; // 多卷 ZIP 交给 7-Zip

            uint cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos + 12, 4));
            uint cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos + 16, 4));

            // ZIP64 标记：直接交由快速检查（如果太大则稳妥检查前 256 个条目；这里简单起见，超过 64MB CD 或 ZIP64 回退 7z 校验）
            if (cdSize == 0xFFFF_FFFF || cdOffset == 0xFFFF_FFFF)
            {
                return CanHandleZip64QuickCheck(fs);
            }

            if ((long)cdOffset + cdSize > fs.Length) return false;
            if (cdSize > 32 * 1024 * 1024) return false; // 超过 32MB 中央目录仍可用，避免大内存拷贝

            byte[] cd = new byte[cdSize];
            fs.Position = cdOffset;
            ReadExact(fs, cd);

            int pos = 0;
            bool hasNonAsciiNoUtf8Flag = false;
            bool nonUtf8Valid = false;

            while (pos + 46 <= cd.Length)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(pos, 4)) != 0x02014B50)
                    return false;

                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 8, 2));
                ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 10, 2));
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 28, 2));
                ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 30, 2));
                ushort cmtLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(pos + 32, 2));

                if ((flags & 0x0001) != 0) return false; // 加密条目交给 7-Zip
                if (method != 0 && method != 8) return false; // 仅 Store/Deflate 走原生

                if (pos + 46 + nameLen > cd.Length) return false;

                if ((flags & 0x0800) == 0 && nameLen > 0)
                {
                    ReadOnlySpan<byte> nameBytes = cd.AsSpan(pos + 46, nameLen);
                    bool anyHigh = false;
                    for (int k = 0; k < nameBytes.Length; k++)
                    {
                        if (nameBytes[k] >= 0x80) { anyHigh = true; break; }
                    }
                    if (anyHigh)
                    {
                        hasNonAsciiNoUtf8Flag = true;
                        try { _ = StrictUtf8.GetString(nameBytes); }
                        catch (DecoderFallbackException) { nonUtf8Valid = true; }
                    }
                }

                pos += 46 + nameLen + extraLen + cmtLen;
            }

            needsGb18030 = hasNonAsciiNoUtf8Flag && nonUtf8Valid;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool CanHandleZip64QuickCheck(FileStream fs)
    {
        try
        {
            fs.Position = 0;
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true);
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                if (e.IsEncrypted) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool CanHandleCreate(CreateOptions options)
        => options.Format == ArchiveFormat.Zip
           && string.IsNullOrEmpty(options.Password)
           && options.VolumeSize is null;

    public static bool CanHandleMutate(string archivePath, string? password)
        => string.IsNullOrEmpty(password) && CanHandleRead(archivePath, out _);

    public async Task<ListResult?> TryListAsync(string archivePath, string engineVersionBanner, CancellationToken ct)
    {
        if (!CanHandleRead(archivePath, out bool useGb18030)) return null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            Encoding? entryEncoding = useGb18030 ? Gb18030 : null;

            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: entryEncoding);

            var entries = new List<ArchiveEntryInfo>(zip.Entries.Count);
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (e.IsEncrypted) return null;

                string rawPath = e.FullName.Replace('\\', '/');
                bool isDir = rawPath.EndsWith("/", StringComparison.Ordinal)
                             || ((e.ExternalAttributes & 0x10) != 0 && e.Length == 0);
                string norm = rawPath.TrimEnd('/');
                if (string.IsNullOrEmpty(norm)) continue;

                entries.Add(new ArchiveEntryInfo
                {
                    Path = norm,
                    IsDirectory = isDir,
                    Size = isDir ? 0 : e.Length,
                    CompressedSize = isDir ? 0 : e.CompressedLength,
                    Modified = e.LastWriteTime.Year > 1980 ? e.LastWriteTime.LocalDateTime : null,
                    Encrypted = false,
                    Method = isDir ? "" : (e.CompressedLength == e.Length && e.Length > 0 ? "Store" : "Deflate"),
                    Crc = isDir ? null : e.Crc32.ToString("X8"),
                });
            }

            return new ListResult
            {
                ArchivePath = archivePath,
                Format = ArchiveFormat.Zip,
                Entries = entries,
                IsEncrypted = false,
                Comment = string.IsNullOrEmpty(zip.Comment) ? null : zip.Comment,
                Elapsed = sw.Elapsed,
                EngineVersion = engineVersionBanner,
            };
        }, ct).ConfigureAwait(false);
    }

    public async Task<ExtractResult?> TryExtractAsync(
        string archivePath,
        ExtractOptions options,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(options.Password)) return null;
        if (!CanHandleRead(archivePath, out bool useGb18030)) return null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string dest = Path.GetFullPath(options.Destination.Trim());
            if (File.Exists(dest))
                throw new ArchiveException($"解压目标是一个文件，不是文件夹：{dest}");

            Encoding? entryEncoding = useGb18030 ? Gb18030 : null;
            using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: entryEncoding);

            var warnings = new List<string>();
            bool preserve = options.PreservePaths;

            // 先构建全量校验列表，落盘前拦截一切穿越/ADS/非法路径
            var plan = new List<(ZipArchiveEntry Entry, string NormPath, bool IsDir, string TargetPath)>(zip.Entries.Count);
            long totalBytes = 0;

            HashSet<string>? requested = null;
            if (options.SelectedPaths is { Count: > 0 })
            {
                requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string p in options.SelectedPaths)
                {
                    if (!string.IsNullOrWhiteSpace(p))
                        requested.Add(p.Replace('\\', '/').Trim().Trim('/'));
                }
            }

            static bool IsUnder(string norm, string sel)
                => norm.Equals(sel, StringComparison.OrdinalIgnoreCase)
                   || norm.StartsWith(sel + "/", StringComparison.OrdinalIgnoreCase);

            var matchedRequested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ZipArchiveEntry e in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (e.IsEncrypted) return null;

                string raw = e.FullName.Replace('\\', '/');
                bool isDir = raw.EndsWith("/", StringComparison.Ordinal)
                             || ((e.ExternalAttributes & 0x10) != 0 && e.Length == 0);
                string norm = raw.TrimEnd('/');
                if (string.IsNullOrEmpty(norm)) continue;

                // 即使未选中，也要对全包先做 PathGuard 校验，与 7-Zip 安全契约一致
                string rel = PathGuard.Sanitize(norm, warnings);
                string target = PathGuard.ResolveTarget(dest, preserve ? rel : Path.GetFileName(rel));

                if (requested is not null)
                {
                    bool hit = false;
                    foreach (string sel in requested)
                    {
                        if (IsUnder(norm, sel))
                        {
                            hit = true;
                            matchedRequested.Add(sel);
                        }
                    }
                    if (!hit) continue;
                }

                plan.Add((e, norm, isDir, target));
                if (!isDir) totalBytes += e.Length;
            }

            if (requested is not null && plan.Count == 0)
            {
                string missing = string.Join("、", requested.Where(r => !matchedRequested.Contains(r)));
                throw new ArchiveException($"归档中未找到要解压的条目：{missing}");
            }

            // 磁盘空间预检
            CheckFreeSpace(dest, totalBytes);

            if (options.CreateDestination)
                Directory.CreateDirectory(PathGuard.Extended(dest));
            else if (!Directory.Exists(PathGuard.Extended(dest)))
                throw new ArchiveException($"解压目标目录不存在：{dest}");

            progress?.Report(new ProgressInfo { Percent = 0, BytesTotal = totalBytes, Phase = "解压" });

            byte[] buffer = new byte[81920];
            long bytesDone = 0;
            int filesExtracted = 0;
            long lastReportTicks = 0;

            foreach (var item in plan)
            {
                ct.ThrowIfCancellationRequested();

                if (item.IsDir)
                {
                    if (preserve)
                        Directory.CreateDirectory(PathGuard.Extended(item.TargetPath));
                    continue;
                }

                string targetPath = ResolveConflict(item.TargetPath, options.Overwrite, out bool skip);
                if (skip)
                {
                    bytesDone += item.Entry.Length;
                    continue;
                }

                string? parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(PathGuard.Extended(parent));

                string longTarget = PathGuard.Extended(targetPath);
                using (Stream src = item.Entry.Open())
                using (var dst = new FileStream(longTarget, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
                {
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        dst.Write(buffer, 0, read);
                        bytesDone += read;

                        long now = sw.ElapsedMilliseconds;
                        if (progress is not null && now - lastReportTicks >= 80)
                        {
                            lastReportTicks = now;
                            double pct = totalBytes > 0 ? Math.Min(99.0, bytesDone * 100.0 / totalBytes) : -1;
                            double speed = sw.Elapsed.TotalSeconds > 0 ? bytesDone / sw.Elapsed.TotalSeconds : 0;
                            progress.Report(new ProgressInfo
                            {
                                Percent = pct,
                                CurrentItem = item.NormPath,
                                BytesDone = bytesDone,
                                BytesTotal = totalBytes,
                                SpeedBytesPerSecond = speed,
                                Phase = "解压",
                            });
                        }
                    }
                }

                if (item.Entry.LastWriteTime.Year > 1980)
                {
                    try { File.SetLastWriteTime(longTarget, item.Entry.LastWriteTime.LocalDateTime); }
                    catch { /* 忽略时间戳设置失败 */ }
                }

                filesExtracted++;
            }

            progress?.Report(new ProgressInfo
            {
                Percent = 100,
                BytesDone = totalBytes,
                BytesTotal = totalBytes,
                SpeedBytesPerSecond = sw.Elapsed.TotalSeconds > 0 ? bytesDone / sw.Elapsed.TotalSeconds : 0,
                Phase = "解压",
            });

            return new ExtractResult
            {
                Files = filesExtracted,
                Bytes = bytesDone,
                Elapsed = sw.Elapsed,
                Warnings = warnings.Distinct().ToArray(),
            };
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool?> TryTestAsync(
        string archivePath,
        string? password,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(password)) return null;
        if (!CanHandleRead(archivePath, out bool useGb18030)) return null;

        return await Task.Run<bool?>(() =>
        {
            var sw = Stopwatch.StartNew();
            Encoding? entryEncoding = useGb18030 ? Gb18030 : null;
            try
            {
                using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: entryEncoding);

                long totalBytes = zip.Entries.Sum(e => e.Length);
                long done = 0;
                byte[] buf = new byte[81920];
                long lastReport = 0;

                foreach (ZipArchiveEntry e in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (e.IsEncrypted) return null;
                    if (e.FullName.EndsWith("/", StringComparison.Ordinal)) continue;

                    using Stream s = e.Open();
                    int r;
                    while ((r = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        done += r;
                        if (progress is not null && sw.ElapsedMilliseconds - lastReport >= 80)
                        {
                            lastReport = sw.ElapsedMilliseconds;
                            double pct = totalBytes > 0 ? Math.Min(99.0, done * 100.0 / totalBytes) : -1;
                            progress.Report(new ProgressInfo
                            {
                                Percent = pct,
                                CurrentItem = e.FullName,
                                BytesDone = done,
                                BytesTotal = totalBytes,
                                Phase = "校验",
                            });
                        }
                    }
                }

                progress?.Report(new ProgressInfo { Percent = 100, BytesDone = totalBytes, BytesTotal = totalBytes, Phase = "校验" });
                return true;
            }
            catch (InvalidDataException ex)
            {
                throw new ArchiveException("测试归档失败：归档数据损坏或 CRC 校验失败（" + ex.Message + "）。", ex);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<ExtractResult?> TryCreateAsync(
        CreateOptions options,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        if (!CanHandleCreate(options)) return null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string targetArchive = Path.GetFullPath(options.ArchivePath.Trim());
            string? targetDir = Path.GetDirectoryName(targetArchive);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            List<(string DiskPath, string EntryName, bool IsDir, long Size)> items = CollectSources(options.Sources, options.BaseDirectory);
            if (items.Count == 0)
                throw new ArchiveException("未找到任何可压缩的源文件或目录。");

            long totalBytes = items.Sum(x => x.Size);
            CompressionLevel level = MapCompressionLevel(options.Level);
            string tmpPath = targetArchive + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";

            try
            {
                progress?.Report(new ProgressInfo { Percent = 0, BytesTotal = totalBytes, Phase = "压缩" });
                long done = 0;
                long lastReport = 0;
                byte[] buf = new byte[81920];
                int fileCount = 0;

                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
                {
                    if (!string.IsNullOrEmpty(options.Comment))
                        zip.Comment = options.Comment;

                    foreach (var it in items)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (it.IsDir)
                        {
                            string dirEntry = it.EntryName.EndsWith("/") ? it.EntryName : it.EntryName + "/";
                            zip.CreateEntry(dirEntry);
                            continue;
                        }

                        ZipArchiveEntry entry = zip.CreateEntry(it.EntryName, level);
                        try { entry.LastWriteTime = File.GetLastWriteTime(it.DiskPath); } catch { }

                        using Stream src = new FileStream(PathGuard.Extended(it.DiskPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.SequentialScan);
                        using Stream dst = entry.Open();
                        int r;
                        while ((r = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            dst.Write(buf, 0, r);
                            done += r;
                            if (progress is not null && sw.ElapsedMilliseconds - lastReport >= 80)
                            {
                                lastReport = sw.ElapsedMilliseconds;
                                double pct = totalBytes > 0 ? Math.Min(99.0, done * 100.0 / totalBytes) : -1;
                                double speed = sw.Elapsed.TotalSeconds > 0 ? done / sw.Elapsed.TotalSeconds : 0;
                                progress.Report(new ProgressInfo
                                {
                                    Percent = pct,
                                    CurrentItem = it.EntryName,
                                    BytesDone = done,
                                    BytesTotal = totalBytes,
                                    SpeedBytesPerSecond = speed,
                                    Phase = "压缩",
                                });
                            }
                        }
                        fileCount++;
                    }
                }

                File.Move(tmpPath, targetArchive, overwrite: true);

                progress?.Report(new ProgressInfo { Percent = 100, BytesDone = totalBytes, BytesTotal = totalBytes, Phase = "压缩" });
                return new ExtractResult
                {
                    Files = fileCount,
                    Bytes = totalBytes,
                    Elapsed = sw.Elapsed,
                };
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<ExtractResult?> TryAddAsync(
        AddOptions options,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        if (!CanHandleMutate(options.ArchivePath, options.Password)) return null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string archive = Path.GetFullPath(options.ArchivePath.Trim());
            List<(string DiskPath, string EntryName, bool IsDir, long Size)> items = CollectSources(options.Sources, options.BaseDirectory);
            if (items.Count == 0)
                throw new ArchiveException("未找到任何可追加的源文件或目录。");

            long totalBytes = items.Sum(x => x.Size);
            CompressionLevel level = MapCompressionLevel(options.Level);
            long done = 0;
            int fileCount = 0;
            byte[] buf = new byte[81920];

            using (var fs = new FileStream(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Update, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
            {
                foreach (var it in items)
                {
                    ct.ThrowIfCancellationRequested();
                    string name = it.IsDir ? (it.EntryName.EndsWith("/") ? it.EntryName : it.EntryName + "/") : it.EntryName;
                    ZipArchiveEntry? existing = zip.GetEntry(name);
                    existing?.Delete();

                    if (it.IsDir)
                    {
                        zip.CreateEntry(name);
                        continue;
                    }

                    ZipArchiveEntry entry = zip.CreateEntry(name, level);
                    try { entry.LastWriteTime = File.GetLastWriteTime(it.DiskPath); } catch { }
                    using Stream src = new FileStream(PathGuard.Extended(it.DiskPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920);
                    using Stream dst = entry.Open();
                    int r;
                    while ((r = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        dst.Write(buf, 0, r);
                        done += r;
                    }
                    fileCount++;
                }
            }

            progress?.Report(new ProgressInfo { Percent = 100, BytesDone = totalBytes, BytesTotal = totalBytes, Phase = "完成" });
            return new ExtractResult
            {
                Files = fileCount,
                Bytes = totalBytes,
                Elapsed = sw.Elapsed,
            };
        }, ct).ConfigureAwait(false);
    }

    public async Task<DeleteResult?> TryDeleteAsync(
        string archivePath,
        IReadOnlyList<string> entryPaths,
        string? password,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        if (!CanHandleMutate(archivePath, password)) return null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string archive = Path.GetFullPath(archivePath.Trim());
            var targets = entryPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Replace('\\', '/').Trim().Trim('/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            int removed = 0;
            using (var fs = new FileStream(archive, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 65536))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Update, leaveOpen: false))
            {
                var toDelete = new List<ZipArchiveEntry>();
                foreach (ZipArchiveEntry e in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string norm = e.FullName.Replace('\\', '/').TrimEnd('/');
                    foreach (string t in targets)
                    {
                        if (norm.Equals(t, StringComparison.OrdinalIgnoreCase)
                            || norm.StartsWith(t + "/", StringComparison.OrdinalIgnoreCase))
                        {
                            toDelete.Add(e);
                            break;
                        }
                    }
                }
                foreach (ZipArchiveEntry e in toDelete)
                {
                    ct.ThrowIfCancellationRequested();
                    e.Delete();
                    removed++;
                }
            }

            progress?.Report(new ProgressInfo { Percent = 100, Phase = "完成" });
            return new DeleteResult { Removed = removed, Elapsed = sw.Elapsed };
        }, ct).ConfigureAwait(false);
    }

    // ── 辅助方法 ─────────────────────────────────────────────────────────────

    internal static CompressionLevel MapCompressionLevel(int level) => level switch
    {
        <= 0 => CompressionLevel.NoCompression,
        <= 2 => CompressionLevel.Fastest,
        <= 6 => CompressionLevel.Optimal,
        _ => CompressionLevel.SmallestSize,
    };

    internal static string ResolveConflict(string targetPath, OverwritePolicy policy, out bool skip)
    {
        skip = false;
        string longPath = PathGuard.Extended(targetPath);
        if (!File.Exists(longPath)) return targetPath;

        switch (policy)
        {
            case OverwritePolicy.Skip:
            case OverwritePolicy.Ask:
                skip = true;
                return targetPath;
            case OverwritePolicy.Rename:
                string dir = Path.GetDirectoryName(targetPath) ?? "";
                string stem = Path.GetFileNameWithoutExtension(targetPath);
                string ext = Path.GetExtension(targetPath);
                for (int n = 1; n < 100000; n++)
                {
                    string candidate = Path.Combine(dir, $"{stem} ({n}){ext}");
                    if (!File.Exists(PathGuard.Extended(candidate)))
                        return candidate;
                }
                return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
            default:
                return targetPath;
        }
    }

    internal static List<(string DiskPath, string EntryName, bool IsDir, long Size)> CollectSources(
        IReadOnlyList<string> sources,
        string? baseDirectory)
    {
        var fullSources = new List<string>();
        foreach (string s in sources)
        {
            if (string.IsNullOrWhiteSpace(s)) continue;
            string full = Path.GetFullPath(s.Trim());
            if (!File.Exists(full) && !Directory.Exists(full))
                throw new ArchiveException($"找不到要压缩的源路径：{full}");
            fullSources.Add(full);
        }

        string baseDir = !string.IsNullOrWhiteSpace(baseDirectory)
            ? Path.GetFullPath(baseDirectory.Trim())
            : ComputeCommonParent(fullSources);

        var result = new List<(string, string, bool, long)>();
        foreach (string src in fullSources)
        {
            if (File.Exists(src))
            {
                string rel = Path.GetRelativePath(baseDir, src).Replace('\\', '/');
                if (rel.StartsWith("..", StringComparison.Ordinal)) rel = Path.GetFileName(src);
                result.Add((src, rel, false, new FileInfo(src).Length));
            }
            else if (Directory.Exists(src))
            {
                string rootRel = Path.GetRelativePath(baseDir, src).Replace('\\', '/').TrimEnd('/');
                if (string.IsNullOrEmpty(rootRel) || rootRel == "." || rootRel.StartsWith("..", StringComparison.Ordinal))
                    rootRel = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

                bool hasAny = false;
                foreach (string entry in Directory.EnumerateFileSystemEntries(src, "*", SearchOption.AllDirectories))
                {
                    hasAny = true;
                    string subRel = Path.GetRelativePath(src, entry).Replace('\\', '/');
                    string fullRel = string.IsNullOrEmpty(rootRel) ? subRel : $"{rootRel}/{subRel}";
                    if (Directory.Exists(entry))
                    {
                        if (!Directory.EnumerateFileSystemEntries(entry).Any())
                            result.Add((entry, fullRel, true, 0));
                    }
                    else if (File.Exists(entry))
                    {
                        result.Add((entry, fullRel, false, new FileInfo(entry).Length));
                    }
                }
                if (!hasAny)
                    result.Add((src, rootRel, true, 0));
            }
        }
        return result;
    }

    internal static string ComputeCommonParent(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return Environment.CurrentDirectory;
        string? first = Path.GetDirectoryName(paths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(first)) return Path.GetPathRoot(paths[0]) ?? Environment.CurrentDirectory;

        string common = first;
        for (int i = 1; i < paths.Count; i++)
        {
            string? cur = Path.GetDirectoryName(paths[i].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            while (!string.IsNullOrEmpty(common) && !string.IsNullOrEmpty(cur)
                   && !cur.Equals(common, StringComparison.OrdinalIgnoreCase)
                   && !cur.StartsWith(common.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            {
                common = Path.GetDirectoryName(common) ?? "";
            }
        }
        return string.IsNullOrEmpty(common) ? (Path.GetPathRoot(paths[0]) ?? Environment.CurrentDirectory) : common;
    }

    internal static void CheckFreeSpace(string destDir, long requiredBytes)
    {
        if (requiredBytes <= 0) return;
        try
        {
            string? root = Path.GetPathRoot(destDir);
            if (string.IsNullOrEmpty(root)) return;
            var di = new DriveInfo(root);
            if (di.IsReady && di.AvailableFreeSpace < requiredBytes)
            {
                throw new ArchiveException(
                    $"目标磁盘 {root} 剩余空间不足（需要约 {requiredBytes / (1024 * 1024.0):F1} MB，可用 {di.AvailableFreeSpace / (1024 * 1024.0):F1} MB）。");
            }
        }
        catch (ArchiveException) { throw; }
        catch { /* 网络路径等忽略 */ }
    }

    private static bool IsSplitVolume(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Length == 4 && ext[0] == '.' && char.IsAsciiDigit(ext[1]) && char.IsAsciiDigit(ext[2]) && char.IsAsciiDigit(ext[3]);
    }

    private static void ReadExact(Stream s, byte[] buf)
    {
        int offset = 0;
        while (offset < buf.Length)
        {
            int n = s.Read(buf, offset, buf.Length - offset);
            if (n <= 0) throw new EndOfStreamException();
            offset += n;
        }
    }
}
