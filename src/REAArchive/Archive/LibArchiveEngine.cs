// LibArchiveEngine.cs — libarchive + libzstd 进程内 P/Invoke 引擎
//
// 职责：
//   1) libzstd.dll（动态加载随包 Resources\zstd\libzstd.dll）：
//      - 进程内流式 ZSTD 压缩与解压（支持级别 0..9 → Zstd 1..19 + 自动多线程 ZSTD_c_nbWorkers）。
//      - 单文件 .zst 的 List / Extract / Test / Create。
//      - 结合 .NET 9 原生 System.Formats.Tar，零临时文件实现 .tar.zst / .tzst 的 List / Extract / Test / Create。
//   2) libarchive（优先随包 Resources\libarchive\archive.dll，其次系统自带 C:\Windows\System32\archiveint.dll）：
//      - 为无加密 TAR / GZ / TGZ / ISO / CAB 等格式提供进程内原生 C 列表、校验与流式解压。
//      - 遇到加密或不支持的过滤器时返回 null，由 ArchiveService 无缝回退 7-Zip。

using System.Diagnostics;
using System.Formats.Tar;
using System.Runtime.InteropServices;

namespace REAArchive.Archive;

internal sealed class LibArchiveEngine
{
    // ── libzstd P/Invoke ─────────────────────────────────────────────────────
    private const int ZSTD_c_compressionLevel = 100;
    private const int ZSTD_c_nbWorkers = 400;
    private const int ZSTD_e_continue = 0;
    private const int ZSTD_e_end = 2;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ZSTD_inBuffer
    {
        public byte* src;
        public nuint size;
        public nuint pos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ZSTD_outBuffer
    {
        public byte* dst;
        public nuint size;
        public nuint pos;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ZstdVersionStringDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ZstdCreateCStreamDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint ZstdFreeCStreamDelegate(nint cctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint ZstdSetParamDelegate(nint cctx, int param, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint ZstdCompressStream2Delegate(nint cctx, ref ZSTD_outBuffer output, ref ZSTD_inBuffer input, int endOp);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ZstdCreateDStreamDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint ZstdFreeDStreamDelegate(nint dctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint ZstdDecompressStreamDelegate(nint dctx, ref ZSTD_outBuffer output, ref ZSTD_inBuffer input);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ZstdIsErrorDelegate(nuint code);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ZstdGetErrorNameDelegate(nuint code);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint ZstdSizeQueryDelegate();

    // ── libarchive P/Invoke ──────────────────────────────────────────────────
    private const int ARCHIVE_EOF = 1;
    private const int ARCHIVE_OK = 0;
    private const int ARCHIVE_WARN = -20;
    private const uint AE_IFMT = 0xF000;
    private const uint AE_IFDIR = 0x4000;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ArchiveVersionStringDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ArchiveReadNewDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ArchiveIntNoArgDelegate(nint a);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ArchiveSetOptionsDelegate(nint a, [MarshalAs(UnmanagedType.LPUTF8Str)] string options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ArchiveOpenFileWDelegate(nint a, [MarshalAs(UnmanagedType.LPWStr)] string filename, nuint blockSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ArchiveNextHeaderDelegate(nint a, out nint entry);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ArchiveEntryPtrDelegate(nint entry);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate long ArchiveEntryInt64Delegate(nint entry);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint ArchiveEntryUIntDelegate(nint entry);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ArchiveEntryBoolDelegate(nint entry);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private unsafe delegate nint ArchiveReadDataDelegate(nint a, byte* buff, nuint len);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ArchiveErrorStringDelegate(nint a);

    // ── libzstd 绑定字段 ─────────────────────────────────────────────────────
    private readonly nint _zstdLib;
    private readonly ZstdCreateCStreamDelegate? _zstdCreateC;
    private readonly ZstdFreeCStreamDelegate? _zstdFreeC;
    private readonly ZstdSetParamDelegate? _zstdSetParam;
    private readonly ZstdCompressStream2Delegate? _zstdCompress2;
    private readonly ZstdCreateDStreamDelegate? _zstdCreateD;
    private readonly ZstdFreeDStreamDelegate? _zstdFreeD;
    private readonly ZstdDecompressStreamDelegate? _zstdDecompress;
    private readonly ZstdIsErrorDelegate? _zstdIsError;
    private readonly ZstdGetErrorNameDelegate? _zstdGetErrorName;
    private readonly int _zstdCInSize = 131072;
    private readonly int _zstdCOutSize = 131072;
    private readonly int _zstdDInSize = 131072;
    private readonly int _zstdDOutSize = 131072;

    // ── libarchive 绑定字段 ──────────────────────────────────────────────────
    private readonly nint _laLib;
    private readonly ArchiveReadNewDelegate? _laReadNew;
    private readonly ArchiveIntNoArgDelegate? _laSupportFilterAll;
    private readonly ArchiveIntNoArgDelegate? _laSupportFormatAll;
    private readonly ArchiveSetOptionsDelegate? _laSetOptions;
    private readonly ArchiveOpenFileWDelegate? _laOpenFilenameW;
    private readonly ArchiveNextHeaderDelegate? _laNextHeader;
    private readonly ArchiveIntNoArgDelegate? _laReadDataSkip;
    private readonly ArchiveReadDataDelegate? _laReadData;
    private readonly ArchiveIntNoArgDelegate? _laReadFree;
    private readonly ArchiveEntryPtrDelegate? _laEntryPathnameUtf8;
    private readonly ArchiveEntryPtrDelegate? _laEntryPathname;
    private readonly ArchiveEntryPtrDelegate? _laEntryPathnameW;
    private readonly ArchiveEntryInt64Delegate? _laEntrySize;
    private readonly ArchiveEntryInt64Delegate? _laEntryMtime;
    private readonly ArchiveEntryUIntDelegate? _laEntryFiletype;
    private readonly ArchiveEntryBoolDelegate? _laEntryIsEncrypted;
    private readonly ArchiveErrorStringDelegate? _laErrorString;

    public bool ZstdAvailable { get; }
    public string ZstdVersion { get; } = "";
    public string? ZstdDllPath { get; }

    public bool LibArchiveAvailable { get; }
    public string LibArchiveVersion { get; } = "";
    public string? LibArchiveDllPath { get; }

    public string Version
    {
        get
        {
            var parts = new List<string>(2);
            if (LibArchiveAvailable) parts.Add(LibArchiveVersion);
            if (ZstdAvailable) parts.Add($"libzstd {ZstdVersion}");
            return parts.Count > 0 ? string.Join(" + ", parts) : "libarchive/zstd 不可用";
        }
    }

    public LibArchiveEngine(string? customDir = null)
    {
        // 1) 加载 libzstd.dll
        ZstdDllPath = ResolveZstdDll(customDir);
        if (ZstdDllPath is not null && NativeLibrary.TryLoad(ZstdDllPath, out _zstdLib))
        {
            try
            {
                var verFn = GetExport<ZstdVersionStringDelegate>(_zstdLib, "ZSTD_versionString");
                ZstdVersion = Marshal.PtrToStringUTF8(verFn()) ?? "1.5";
                _zstdCreateC = GetExport<ZstdCreateCStreamDelegate>(_zstdLib, "ZSTD_createCStream");
                _zstdFreeC = GetExport<ZstdFreeCStreamDelegate>(_zstdLib, "ZSTD_freeCStream");
                _zstdSetParam = GetExport<ZstdSetParamDelegate>(_zstdLib, "ZSTD_CCtx_setParameter");
                _zstdCompress2 = GetExport<ZstdCompressStream2Delegate>(_zstdLib, "ZSTD_compressStream2");
                _zstdCreateD = GetExport<ZstdCreateDStreamDelegate>(_zstdLib, "ZSTD_createDStream");
                _zstdFreeD = GetExport<ZstdFreeDStreamDelegate>(_zstdLib, "ZSTD_freeDStream");
                _zstdDecompress = GetExport<ZstdDecompressStreamDelegate>(_zstdLib, "ZSTD_decompressStream");
                _zstdIsError = GetExport<ZstdIsErrorDelegate>(_zstdLib, "ZSTD_isError");
                _zstdGetErrorName = GetExport<ZstdGetErrorNameDelegate>(_zstdLib, "ZSTD_getErrorName");
                _zstdCInSize = (int)GetExport<ZstdSizeQueryDelegate>(_zstdLib, "ZSTD_CStreamInSize")();
                _zstdCOutSize = (int)GetExport<ZstdSizeQueryDelegate>(_zstdLib, "ZSTD_CStreamOutSize")();
                _zstdDInSize = (int)GetExport<ZstdSizeQueryDelegate>(_zstdLib, "ZSTD_DStreamInSize")();
                _zstdDOutSize = (int)GetExport<ZstdSizeQueryDelegate>(_zstdLib, "ZSTD_DStreamOutSize")();
                ZstdAvailable = true;
            }
            catch
            {
                NativeLibrary.Free(_zstdLib);
                _zstdLib = 0;
            }
        }

        // 2) 加载 libarchive (archive.dll / System32\archiveint.dll)
        LibArchiveDllPath = ResolveLibArchiveDll(customDir);
        if (LibArchiveDllPath is not null && NativeLibrary.TryLoad(LibArchiveDllPath, out _laLib))
        {
            try
            {
                var verFn = GetExport<ArchiveVersionStringDelegate>(_laLib, "archive_version_string");
                LibArchiveVersion = Marshal.PtrToStringUTF8(verFn()) ?? "libarchive";
                _laReadNew = GetExport<ArchiveReadNewDelegate>(_laLib, "archive_read_new");
                _laSupportFilterAll = GetExport<ArchiveIntNoArgDelegate>(_laLib, "archive_read_support_filter_all");
                _laSupportFormatAll = GetExport<ArchiveIntNoArgDelegate>(_laLib, "archive_read_support_format_all");
                if (NativeLibrary.TryGetExport(_laLib, "archive_read_set_options", out nint optPtr))
                    _laSetOptions = Marshal.GetDelegateForFunctionPointer<ArchiveSetOptionsDelegate>(optPtr);
                _laOpenFilenameW = GetExport<ArchiveOpenFileWDelegate>(_laLib, "archive_read_open_filename_w");
                _laNextHeader = GetExport<ArchiveNextHeaderDelegate>(_laLib, "archive_read_next_header");
                _laReadDataSkip = GetExport<ArchiveIntNoArgDelegate>(_laLib, "archive_read_data_skip");
                _laReadData = GetExport<ArchiveReadDataDelegate>(_laLib, "archive_read_data");
                _laReadFree = GetExport<ArchiveIntNoArgDelegate>(_laLib, "archive_read_free");
                _laEntryPathnameW = GetExport<ArchiveEntryPtrDelegate>(_laLib, "archive_entry_pathname_w");
                _laEntryPathname = GetExport<ArchiveEntryPtrDelegate>(_laLib, "archive_entry_pathname");
                if (NativeLibrary.TryGetExport(_laLib, "archive_entry_pathname_utf8", out nint utf8Ptr))
                    _laEntryPathnameUtf8 = Marshal.GetDelegateForFunctionPointer<ArchiveEntryPtrDelegate>(utf8Ptr);
                _laEntrySize = GetExport<ArchiveEntryInt64Delegate>(_laLib, "archive_entry_size");
                _laEntryMtime = GetExport<ArchiveEntryInt64Delegate>(_laLib, "archive_entry_mtime");
                _laEntryFiletype = GetExport<ArchiveEntryUIntDelegate>(_laLib, "archive_entry_filetype");
                _laEntryIsEncrypted = GetExport<ArchiveEntryBoolDelegate>(_laLib, "archive_entry_is_encrypted");
                _laErrorString = GetExport<ArchiveErrorStringDelegate>(_laLib, "archive_error_string");
                LibArchiveAvailable = true;
            }
            catch
            {
                NativeLibrary.Free(_laLib);
                _laLib = 0;
            }
        }
    }

    private static T GetExport<T>(nint handle, string name) where T : Delegate
        => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));

    // ══════════════════════════════════════════════════════════════════════════
    // ZSTD / TAR.ZST 全功能实现（libzstd.dll + .NET 9 System.Formats.Tar）
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<ListResult> ListZstdAsync(string archivePath, ArchiveFormat format, string engineBanner, CancellationToken ct)
    {
        RequireZstd();
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            if (format == ArchiveFormat.TarZstd)
            {
                var entries = new List<ArchiveEntryInfo>();
                using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
                using var zs = new ZstdDecompressStream(this, fs);
                using var tar = new TarReader(zs, leaveOpen: false);

                TarEntry? e;
                while ((e = tar.GetNextEntry(copyData: false)) is not null)
                {
                    ct.ThrowIfCancellationRequested();
                    string norm = e.Name.Replace('\\', '/').TrimEnd('/');
                    if (string.IsNullOrEmpty(norm)) continue;
                    bool isDir = e.EntryType == TarEntryType.Directory;
                    entries.Add(new ArchiveEntryInfo
                    {
                        Path = norm,
                        IsDirectory = isDir,
                        Size = isDir ? 0 : e.Length,
                        CompressedSize = -1,
                        Modified = e.ModificationTime.Year > 1970 ? e.ModificationTime.LocalDateTime : null,
                        Encrypted = false,
                        Method = "ZSTD/TAR",
                    });
                }

                return new ListResult
                {
                    ArchivePath = archivePath,
                    Format = ArchiveFormat.TarZstd,
                    Entries = entries,
                    IsEncrypted = false,
                    Elapsed = sw.Elapsed,
                    EngineVersion = engineBanner,
                };
            }
            else
            {
                // 单文件 .zst：按归档名去 .zst 后缀合成条目
                var fi = new FileInfo(archivePath);
                string innerName = Path.GetFileNameWithoutExtension(archivePath);
                if (string.IsNullOrEmpty(innerName)) innerName = fi.Name + ".out";

                var entry = new ArchiveEntryInfo
                {
                    Path = innerName,
                    IsDirectory = false,
                    Size = fi.Length, // 压缩流未知原始大小时用压缩体积占位或实际探测
                    CompressedSize = fi.Length,
                    Modified = fi.LastWriteTime,
                    Encrypted = false,
                    Method = "ZSTD",
                };

                return new ListResult
                {
                    ArchivePath = archivePath,
                    Format = ArchiveFormat.Zstd,
                    Entries = new[] { entry },
                    IsEncrypted = false,
                    Elapsed = sw.Elapsed,
                    EngineVersion = engineBanner,
                };
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<ExtractResult> ExtractZstdAsync(
        string archivePath,
        ArchiveFormat format,
        ExtractOptions options,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        RequireZstd();
        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string dest = Path.GetFullPath(options.Destination.Trim());
            if (File.Exists(dest))
                throw new ArchiveException($"解压目标是一个文件，不是文件夹：{dest}");

            if (options.CreateDestination)
                Directory.CreateDirectory(PathGuard.Extended(dest));
            else if (!Directory.Exists(PathGuard.Extended(dest)))
                throw new ArchiveException($"解压目标目录不存在：{dest}");

            var warnings = new List<string>();
            bool preserve = options.PreservePaths;
            long totalFileBytes = new FileInfo(archivePath).Length;
            progress?.Report(new ProgressInfo { Percent = 0, BytesTotal = totalFileBytes, Phase = "解压" });

            if (format == ArchiveFormat.Zstd)
            {
                string innerName = Path.GetFileNameWithoutExtension(archivePath);
                if (string.IsNullOrEmpty(innerName)) innerName = "output";
                string rel = PathGuard.Sanitize(innerName, warnings);
                string target = PathGuard.ResolveTarget(dest, preserve ? rel : Path.GetFileName(rel));
                target = NativeZipEngine.ResolveConflict(target, options.Overwrite, out bool skip);

                long written = 0;
                if (!skip)
                {
                    string longTarget = PathGuard.Extended(target);
                    using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
                    using var zs = new ZstdDecompressStream(this, fs);
                    using var dst = new FileStream(longTarget, FileMode.Create, FileAccess.Write, FileShare.None, 81920);
                    byte[] buf = new byte[81920];
                    int r;
                    long lastRep = 0;
                    while ((r = zs.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        dst.Write(buf, 0, r);
                        written += r;
                        if (progress is not null && sw.ElapsedMilliseconds - lastRep >= 80)
                        {
                            lastRep = sw.ElapsedMilliseconds;
                            double pct = totalFileBytes > 0 ? Math.Min(99.0, fs.Position * 100.0 / totalFileBytes) : -1;
                            progress.Report(new ProgressInfo { Percent = pct, CurrentItem = innerName, BytesDone = written, Phase = "解压" });
                        }
                    }
                }

                progress?.Report(new ProgressInfo { Percent = 100, BytesDone = written, BytesTotal = written, Phase = "完成" });
                return new ExtractResult { Files = skip ? 0 : 1, Bytes = written, Elapsed = sw.Elapsed, Warnings = warnings };
            }

            // TarZstd (.tar.zst / .tzst)
            HashSet<string>? requested = null;
            if (options.SelectedPaths is { Count: > 0 })
            {
                requested = options.SelectedPaths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p.Replace('\\', '/').Trim().Trim('/'))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            static bool IsUnder(string norm, string sel)
                => norm.Equals(sel, StringComparison.OrdinalIgnoreCase)
                   || norm.StartsWith(sel + "/", StringComparison.OrdinalIgnoreCase);

            int files = 0;
            long bytesDone = 0;
            long lastReport = 0;
            byte[] buffer = new byte[81920];

            using (var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan))
            using (var zs = new ZstdDecompressStream(this, fs))
            using (var tar = new TarReader(zs, leaveOpen: false))
            {
                TarEntry? entry;
                while ((entry = tar.GetNextEntry(copyData: false)) is not null)
                {
                    ct.ThrowIfCancellationRequested();
                    string norm = entry.Name.Replace('\\', '/').TrimEnd('/');
                    if (string.IsNullOrEmpty(norm)) continue;

                    string rel = PathGuard.Sanitize(norm, warnings);
                    string target = PathGuard.ResolveTarget(dest, preserve ? rel : Path.GetFileName(rel));

                    if (requested is not null && !requested.Any(sel => IsUnder(norm, sel)))
                        continue;

                    if (entry.EntryType == TarEntryType.Directory)
                    {
                        if (preserve) Directory.CreateDirectory(PathGuard.Extended(target));
                        continue;
                    }
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                        continue;

                    string finalTarget = NativeZipEngine.ResolveConflict(target, options.Overwrite, out bool skip);
                    if (skip) continue;

                    string? parent = Path.GetDirectoryName(finalTarget);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(PathGuard.Extended(parent));

                    string longTarget = PathGuard.Extended(finalTarget);
                    using (var dst = new FileStream(longTarget, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
                    {
                        if (entry.DataStream is not null)
                        {
                            int r;
                            while ((r = entry.DataStream.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                dst.Write(buffer, 0, r);
                                bytesDone += r;
                                if (progress is not null && sw.ElapsedMilliseconds - lastReport >= 80)
                                {
                                    lastReport = sw.ElapsedMilliseconds;
                                    double pct = totalFileBytes > 0 ? Math.Min(99.0, fs.Position * 100.0 / totalFileBytes) : -1;
                                    progress.Report(new ProgressInfo
                                    {
                                        Percent = pct,
                                        CurrentItem = norm,
                                        BytesDone = bytesDone,
                                        Phase = "解压",
                                    });
                                }
                            }
                        }
                    }

                    if (entry.ModificationTime.Year > 1970)
                    {
                        try { File.SetLastWriteTime(longTarget, entry.ModificationTime.LocalDateTime); } catch { }
                    }
                    files++;
                }
            }

            if (requested is not null && files == 0)
                throw new ArchiveException("归档中未找到要解压的条目。");

            progress?.Report(new ProgressInfo { Percent = 100, BytesDone = bytesDone, BytesTotal = bytesDone, Phase = "完成" });
            return new ExtractResult
            {
                Files = files,
                Bytes = bytesDone,
                Elapsed = sw.Elapsed,
                Warnings = warnings.Distinct().ToArray(),
            };
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> TestZstdAsync(string archivePath, ArchiveFormat format, IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        RequireZstd();
        return await Task.Run(() =>
        {
            try
            {
                byte[] buf = new byte[81920];
                using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan);
                using var zs = new ZstdDecompressStream(this, fs);

                if (format == ArchiveFormat.TarZstd)
                {
                    using var tar = new TarReader(zs, leaveOpen: false);
                    TarEntry? e;
                    while ((e = tar.GetNextEntry(copyData: false)) is not null)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (e.DataStream is not null)
                        {
                            while (e.DataStream.Read(buf, 0, buf.Length) > 0)
                                ct.ThrowIfCancellationRequested();
                        }
                    }
                }
                else
                {
                    while (zs.Read(buf, 0, buf.Length) > 0)
                        ct.ThrowIfCancellationRequested();
                }

                progress?.Report(new ProgressInfo { Percent = 100, Phase = "完成" });
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (ArchiveException) { throw; }
            catch (Exception ex)
            {
                throw new ArchiveException("ZSTD 完整性校验失败：" + ex.Message, ex);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<ExtractResult> CreateZstdAsync(CreateOptions options, IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        RequireZstd();
        if (!string.IsNullOrEmpty(options.Password))
            throw new ArchiveException("ZSTD / TAR.ZST 格式本身不支持加密；如需密码保护请改选 7z 或 ZIP。");

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string targetArchive = Path.GetFullPath(options.ArchivePath.Trim());
            string? targetDir = Path.GetDirectoryName(targetArchive);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            List<(string DiskPath, string EntryName, bool IsDir, long Size)> items = NativeZipEngine.CollectSources(options.Sources, options.BaseDirectory);
            if (items.Count == 0)
                throw new ArchiveException("未找到任何可压缩的源文件或目录。");

            if (options.Format == ArchiveFormat.Zstd && (items.Count > 1 || items[0].IsDir))
                throw new ArchiveException("单文件 .zst 格式只能压缩单个文件；压缩多个文件或文件夹请选择 .tar.zst。");

            long totalBytes = items.Sum(x => x.Size);
            int zstdLevel = options.Level switch
            {
                <= 0 => 1,
                1 => 1,
                <= 3 => 3,
                <= 5 => 6,
                <= 7 => 11,
                _ => 17,
            };

            string tmpPath = targetArchive + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try
            {
                progress?.Report(new ProgressInfo { Percent = 0, BytesTotal = totalBytes, Phase = "压缩" });
                long done = 0;
                long lastReport = 0;
                byte[] buf = new byte[81920];
                int fileCount = 0;

                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                using (var zs = new ZstdCompressStream(this, fs, zstdLevel))
                {
                    if (options.Format == ArchiveFormat.Zstd)
                    {
                        var it = items[0];
                        using var src = new FileStream(PathGuard.Extended(it.DiskPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.SequentialScan);
                        int r;
                        while ((r = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            zs.Write(buf, 0, r);
                            done += r;
                            if (progress is not null && sw.ElapsedMilliseconds - lastReport >= 80)
                            {
                                lastReport = sw.ElapsedMilliseconds;
                                double pct = totalBytes > 0 ? Math.Min(99.0, done * 100.0 / totalBytes) : -1;
                                progress.Report(new ProgressInfo { Percent = pct, CurrentItem = it.EntryName, BytesDone = done, BytesTotal = totalBytes, Phase = "压缩" });
                            }
                        }
                        fileCount = 1;
                    }
                    else
                    {
                        using var tar = new TarWriter(zs, TarEntryFormat.Pax, leaveOpen: true);
                        foreach (var it in items)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (it.IsDir)
                            {
                                var dirEntry = new PaxTarEntry(TarEntryType.Directory, it.EntryName.EndsWith("/") ? it.EntryName : it.EntryName + "/");
                                tar.WriteEntry(dirEntry);
                                continue;
                            }

                            using var src = new FileStream(PathGuard.Extended(it.DiskPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.SequentialScan);
                            var fe = new PaxTarEntry(TarEntryType.RegularFile, it.EntryName)
                            {
                                DataStream = src,
                                ModificationTime = File.GetLastWriteTimeUtc(it.DiskPath),
                            };
                            tar.WriteEntry(fe);
                            done += it.Size;
                            fileCount++;

                            if (progress is not null && sw.ElapsedMilliseconds - lastReport >= 80)
                            {
                                lastReport = sw.ElapsedMilliseconds;
                                double pct = totalBytes > 0 ? Math.Min(99.0, done * 100.0 / totalBytes) : -1;
                                progress.Report(new ProgressInfo { Percent = pct, CurrentItem = it.EntryName, BytesDone = done, BytesTotal = totalBytes, Phase = "压缩" });
                            }
                        }
                    }
                }

                File.Move(tmpPath, targetArchive, overwrite: true);
                progress?.Report(new ProgressInfo { Percent = 100, BytesDone = totalBytes, BytesTotal = totalBytes, Phase = "完成" });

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

    // ══════════════════════════════════════════════════════════════════════════
    // libarchive 进程内 List / Extract / Test（用于 TAR / GZ / TGZ / ISO 等无密流）
    // ══════════════════════════════════════════════════════════════════════════

    public async Task<ListResult?> TryListLibArchiveAsync(string archivePath, ArchiveFormat format, string engineBanner, CancellationToken ct)
    {
        if (!LibArchiveAvailable) return null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            nint a = _laReadNew!();
            if (a == 0) return null;
            try
            {
                _laSupportFilterAll!(a);
                _laSupportFormatAll!(a);
                _laSetOptions?.Invoke(a, "hdrcharset=UTF-8");
                if (_laOpenFilenameW!(a, archivePath, 65536) != ARCHIVE_OK) return null;

                var entries = new List<ArchiveEntryInfo>();
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int r = _laNextHeader!(a, out nint entry);
                    if (r == ARCHIVE_EOF) break;
                    if (r < ARCHIVE_WARN) return null; // 遇到不支持的过滤器/加密则优雅回退 7-Zip

                    if (_laEntryIsEncrypted!(entry) > 0) return null;

                    string raw = ReadLibArchivePath(entry);
                    string norm = raw.Replace('\\', '/').TrimEnd('/');
                    if (string.IsNullOrEmpty(norm))
                    {
                        _laReadDataSkip!(a);
                        continue;
                    }

                    uint ftype = _laEntryFiletype!(entry) & AE_IFMT;
                    bool isDir = ftype == AE_IFDIR || raw.EndsWith("/", StringComparison.Ordinal);
                    long size = Math.Max(0, _laEntrySize!(entry));
                    long mtime = _laEntryMtime!(entry);

                    entries.Add(new ArchiveEntryInfo
                    {
                        Path = norm,
                        IsDirectory = isDir,
                        Size = isDir ? 0 : size,
                        CompressedSize = -1,
                        Modified = mtime > 0 ? DateTimeOffset.FromUnixTimeSeconds(mtime).LocalDateTime : null,
                        Encrypted = false,
                        Method = $"libarchive/{format}",
                    });

                    _laReadDataSkip!(a);
                }

                if (entries.Count == 0) return null;

                return new ListResult
                {
                    ArchivePath = archivePath,
                    Format = format,
                    Entries = entries,
                    IsEncrypted = false,
                    Elapsed = sw.Elapsed,
                    EngineVersion = engineBanner,
                };
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                return null;
            }
            finally
            {
                _laReadFree!(a);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<ExtractResult?> TryExtractLibArchiveAsync(
        string archivePath,
        ArchiveFormat format,
        ExtractOptions options,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        if (!LibArchiveAvailable || !string.IsNullOrEmpty(options.Password)) return null;

        ListResult? listing = await TryListLibArchiveAsync(archivePath, format, Version, ct).ConfigureAwait(false);
        if (listing is null) return null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            string dest = Path.GetFullPath(options.Destination.Trim());
            if (File.Exists(dest))
                throw new ArchiveException($"解压目标是一个文件，不是文件夹：{dest}");

            var warnings = new List<string>();
            bool preserve = options.PreservePaths;
            var targetMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (ArchiveEntryInfo e in listing.Entries)
            {
                string rel = PathGuard.Sanitize(e.Path, warnings);
                string target = PathGuard.ResolveTarget(dest, preserve ? rel : Path.GetFileName(rel));
                targetMap[e.Path] = target;
            }

            HashSet<string>? requested = null;
            if (options.SelectedPaths is { Count: > 0 })
            {
                requested = options.SelectedPaths
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p.Replace('\\', '/').Trim().Trim('/'))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            static bool IsUnder(string norm, string sel)
                => norm.Equals(sel, StringComparison.OrdinalIgnoreCase)
                   || norm.StartsWith(sel + "/", StringComparison.OrdinalIgnoreCase);

            long totalBytes = listing.Entries
                .Where(e => !e.IsDirectory && (requested is null || requested.Any(s => IsUnder(e.Path, s))))
                .Sum(e => e.Size);

            NativeZipEngine.CheckFreeSpace(dest, totalBytes);
            if (options.CreateDestination)
                Directory.CreateDirectory(PathGuard.Extended(dest));
            else if (!Directory.Exists(PathGuard.Extended(dest)))
                throw new ArchiveException($"解压目标目录不存在：{dest}");

            progress?.Report(new ProgressInfo { Percent = 0, BytesTotal = totalBytes, Phase = "解压" });

            nint a = _laReadNew!();
            if (a == 0) return null;
            try
            {
                _laSupportFilterAll!(a);
                _laSupportFormatAll!(a);
                _laSetOptions?.Invoke(a, "hdrcharset=UTF-8");
                if (_laOpenFilenameW!(a, archivePath, 65536) != ARCHIVE_OK) return null;

                byte[] buf = new byte[81920];
                int files = 0;
                long bytesDone = 0;
                long lastReport = 0;

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int r = _laNextHeader!(a, out nint entry);
                    if (r == ARCHIVE_EOF) break;
                    if (r < ARCHIVE_WARN) return null;

                    string raw = ReadLibArchivePath(entry);
                    string norm = raw.Replace('\\', '/').TrimEnd('/');
                    if (string.IsNullOrEmpty(norm) || !targetMap.TryGetValue(norm, out string? mappedTarget))
                    {
                        _laReadDataSkip!(a);
                        continue;
                    }

                    if (requested is not null && !requested.Any(s => IsUnder(norm, s)))
                    {
                        _laReadDataSkip!(a);
                        continue;
                    }

                    uint ftype = _laEntryFiletype!(entry) & AE_IFMT;
                    bool isDir = ftype == AE_IFDIR || raw.EndsWith("/", StringComparison.Ordinal);
                    if (isDir)
                    {
                        if (preserve) Directory.CreateDirectory(PathGuard.Extended(mappedTarget));
                        _laReadDataSkip!(a);
                        continue;
                    }

                    string finalTarget = NativeZipEngine.ResolveConflict(mappedTarget, options.Overwrite, out bool skip);
                    if (skip)
                    {
                        _laReadDataSkip!(a);
                        continue;
                    }

                    string? parent = Path.GetDirectoryName(finalTarget);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(PathGuard.Extended(parent));

                    string longTarget = PathGuard.Extended(finalTarget);
                    using (var dst = new FileStream(longTarget, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
                    {
                        unsafe
                        {
                            fixed (byte* pBuf = buf)
                            {
                                while (true)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    nint n = _laReadData!(a, pBuf, (nuint)buf.Length);
                                    if (n == 0) break;
                                    if (n < 0)
                                    {
                                        string err = Marshal.PtrToStringUTF8(_laErrorString!(a)) ?? "读取数据错误";
                                        throw new ArchiveException($"libarchive 解压失败（{norm}）：{err}");
                                    }
                                    dst.Write(buf, 0, (int)n);
                                    bytesDone += (long)n;
                                    if (progress is not null && sw.ElapsedMilliseconds - lastReport >= 80)
                                    {
                                        lastReport = sw.ElapsedMilliseconds;
                                        double pct = totalBytes > 0 ? Math.Min(99.0, bytesDone * 100.0 / totalBytes) : -1;
                                        progress.Report(new ProgressInfo
                                        {
                                            Percent = pct,
                                            CurrentItem = norm,
                                            BytesDone = bytesDone,
                                            BytesTotal = totalBytes,
                                            Phase = "解压",
                                        });
                                    }
                                }
                            }
                        }
                    }

                    long mtime = _laEntryMtime!(entry);
                    if (mtime > 0)
                    {
                        try { File.SetLastWriteTime(longTarget, DateTimeOffset.FromUnixTimeSeconds(mtime).LocalDateTime); } catch { }
                    }
                    files++;
                }

                if (requested is not null && files == 0)
                    throw new ArchiveException("归档中未找到要解压的条目。");

                progress?.Report(new ProgressInfo { Percent = 100, BytesDone = bytesDone, BytesTotal = totalBytes, Phase = "解压" });
                return new ExtractResult
                {
                    Files = files,
                    Bytes = bytesDone,
                    Elapsed = sw.Elapsed,
                    Warnings = warnings.Distinct().ToArray(),
                };
            }
            finally
            {
                _laReadFree!(a);
            }
        }, ct).ConfigureAwait(false);
    }

    // ── ZSTD 托管流封装 ──────────────────────────────────────────────────────

    private string ReadLibArchivePath(nint entry)
    {
        if (_laEntryPathnameUtf8 is not null)
        {
            nint p = _laEntryPathnameUtf8(entry);
            if (p != 0)
            {
                string? s = Marshal.PtrToStringUTF8(p);
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        if (_laEntryPathname is not null)
        {
            nint p = _laEntryPathname(entry);
            if (p != 0)
            {
                string? s = Marshal.PtrToStringUTF8(p);
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        return Marshal.PtrToStringUni(_laEntryPathnameW!(entry)) ?? "";
    }

    private void RequireZstd()
    {
        if (!ZstdAvailable)
            throw new ArchiveException("未找到 libzstd.dll 引擎（Resources\\zstd\\libzstd.dll），无法处理 ZSTD 归档。");
    }

    private void CheckZstdError(nuint code, string op)
    {
        if (_zstdIsError!(code) != 0)
        {
            string msg = Marshal.PtrToStringUTF8(_zstdGetErrorName!(code)) ?? $"code={code}";
            throw new ArchiveException($"{op}失败（libzstd）：{msg}");
        }
    }

    private sealed unsafe class ZstdDecompressStream : Stream
    {
        private readonly LibArchiveEngine _owner;
        private readonly Stream _inner;
        private nint _dctx;
        private readonly byte[] _inBuf;
        private int _inPos;
        private int _inSize;
        private bool _eof;
        private nuint _lastRet;

        public ZstdDecompressStream(LibArchiveEngine owner, Stream inner)
        {
            _owner = owner;
            _inner = inner;
            _dctx = owner._zstdCreateD!();
            if (_dctx == 0) throw new ArchiveException("无法初始化 libzstd 解压上下文。");
            _inBuf = new byte[Math.Max(65536, owner._zstdDInSize)];
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_eof || count == 0) return 0;

            fixed (byte* pOut = &buffer[offset])
            fixed (byte* pIn = _inBuf)
            {
                var outBuf = new ZSTD_outBuffer { dst = pOut, size = (nuint)count, pos = 0 };
                while (outBuf.pos == 0)
                {
                    if (_inPos >= _inSize)
                    {
                        _inSize = _inner.Read(_inBuf, 0, _inBuf.Length);
                        _inPos = 0;
                        if (_inSize == 0)
                        {
                            _eof = true;
                            if (_lastRet != 0)
                                throw new ArchiveException("ZSTD 数据流不完整或已截断损坏。");
                            return 0;
                        }
                    }

                    var inBuf = new ZSTD_inBuffer { src = pIn, size = (nuint)_inSize, pos = (nuint)_inPos };
                    nuint ret = _owner._zstdDecompress!(_dctx, ref outBuf, ref inBuf);
                    _owner.CheckZstdError(ret, "ZSTD 解压");
                    _lastRet = ret;
                    _inPos = (int)inBuf.pos;
                }
                return (int)outBuf.pos;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (_dctx != 0)
            {
                _owner._zstdFreeD!(_dctx);
                _dctx = 0;
            }
            base.Dispose(disposing);
        }
    }

    private sealed unsafe class ZstdCompressStream : Stream
    {
        private readonly LibArchiveEngine _owner;
        private readonly Stream _inner;
        private nint _cctx;
        private readonly byte[] _outBuf;
        private bool _finished;

        public ZstdCompressStream(LibArchiveEngine owner, Stream inner, int level)
        {
            _owner = owner;
            _inner = inner;
            _cctx = owner._zstdCreateC!();
            if (_cctx == 0) throw new ArchiveException("无法初始化 libzstd 压缩上下文。");

            owner.CheckZstdError(owner._zstdSetParam!(_cctx, ZSTD_c_compressionLevel, level), "设置 ZSTD 压缩级别");
            int workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
            _ = owner._zstdSetParam!(_cctx, ZSTD_c_nbWorkers, workers); // 若不支持多线程静默忽略

            _outBuf = new byte[Math.Max(65536, owner._zstdCOutSize)];
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count == 0) return;
            fixed (byte* pIn = &buffer[offset])
            fixed (byte* pOut = _outBuf)
            {
                var inBuf = new ZSTD_inBuffer { src = pIn, size = (nuint)count, pos = 0 };
                while (inBuf.pos < inBuf.size)
                {
                    var outBuf = new ZSTD_outBuffer { dst = pOut, size = (nuint)_outBuf.Length, pos = 0 };
                    nuint ret = _owner._zstdCompress2!(_cctx, ref outBuf, ref inBuf, ZSTD_e_continue);
                    _owner.CheckZstdError(ret, "ZSTD 压缩");
                    if (outBuf.pos > 0) _inner.Write(_outBuf, 0, (int)outBuf.pos);
                }
            }
        }

        public override void Flush() => _inner.Flush();

        private void Finish()
        {
            if (_finished || _cctx == 0) return;
            _finished = true;
            fixed (byte* pOut = _outBuf)
            {
                var emptyIn = new ZSTD_inBuffer { src = null, size = 0, pos = 0 };
                nuint remaining;
                do
                {
                    var outBuf = new ZSTD_outBuffer { dst = pOut, size = (nuint)_outBuf.Length, pos = 0 };
                    remaining = _owner._zstdCompress2!(_cctx, ref outBuf, ref emptyIn, ZSTD_e_end);
                    _owner.CheckZstdError(remaining, "ZSTD 结束帧写入");
                    if (outBuf.pos > 0) _inner.Write(_outBuf, 0, (int)outBuf.pos);
                } while (remaining != 0);
            }
            _inner.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing) Finish();
            }
            finally
            {
                if (_cctx != 0)
                {
                    _owner._zstdFreeC!(_cctx);
                    _cctx = 0;
                }
            }
            base.Dispose(disposing);
        }
    }

    // ── DLL 定位 ─────────────────────────────────────────────────────────────

    private static string? ResolveZstdDll(string? customDir)
    {
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            foreach (string sub in new[] { "libzstd.dll", Path.Combine("zstd", "libzstd.dll") })
            {
                string p = Path.Combine(customDir, sub);
                if (File.Exists(p)) return Path.GetFullPath(p);
            }
        }

        string baseDir = AppContext.BaseDirectory;
        foreach (string c in new[]
        {
            Path.Combine(baseDir, "Resources", "zstd", "libzstd.dll"),
            Path.Combine(baseDir, "zstd", "libzstd.dll"),
            Path.Combine(baseDir, "libzstd.dll"),
        })
        {
            if (File.Exists(c)) return Path.GetFullPath(c);
        }

        var dir = new DirectoryInfo(baseDir);
        for (int depth = 0; dir is not null && depth < 10; depth++, dir = dir.Parent)
        {
            string a = Path.Combine(dir.FullName, "Resources", "zstd", "libzstd.dll");
            if (File.Exists(a)) return Path.GetFullPath(a);
            string b = Path.Combine(dir.FullName, "src", "REAArchive", "Resources", "zstd", "libzstd.dll");
            if (File.Exists(b)) return Path.GetFullPath(b);
        }

        try
        {
            string? provisioned = EngineProvisioner.TryEnsureAddon("REAArchive.engine.libzstd.dll", "libzstd.dll");
            if (provisioned is not null && File.Exists(provisioned)) return provisioned;
        }
        catch { }

        return null;
    }

    private static string? ResolveLibArchiveDll(string? customDir)
    {
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            foreach (string sub in new[] { "archive.dll", Path.Combine("libarchive", "archive.dll") })
            {
                string p = Path.Combine(customDir, sub);
                if (File.Exists(p)) return Path.GetFullPath(p);
            }
        }

        string baseDir = AppContext.BaseDirectory;
        foreach (string c in new[]
        {
            Path.Combine(baseDir, "Resources", "libarchive", "archive.dll"),
            Path.Combine(baseDir, "archive.dll"),
        })
        {
            if (File.Exists(c)) return Path.GetFullPath(c);
        }

        // Windows 10/11 原生系统自带的 libarchive（BSD 协议，零额外体积）
        string sysArchive = Path.Combine(Environment.SystemDirectory, "archiveint.dll");
        if (File.Exists(sysArchive)) return sysArchive;

        return null;
    }
}
