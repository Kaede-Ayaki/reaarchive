// UnRarEngine.cs — RARLAB 官方 UnRAR64.dll 进程内 P/Invoke 引擎
//
// 职责：
//   - 动态加载随包 Resources\unrar\UnRAR64.dll（开发期直接加载，单文件发布由 EngineProvisioner 释放）。
//   - 负责 RAR / RAR5（含加密头、固实、分卷）的进程内 List / Extract / Test。
//   - 密码全程通过 UCM_NEEDPASSWORDW 内存回调传递，绝不经过命令行。
//   - 解压前全量经 PathGuard 校验目录穿越 / ADS / 非法字符 / 长路径；支持实时字节进度与即时取消。
//   - 若 DLL 未找到，Available = false，ArchiveService 自动无缝回退到 7-Zip。

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace REAArchive.Archive;

internal sealed class UnRarEngine
{
    // ── UnRAR 常量（依据官方 unrar.h）──────────────────────────────────────
    private const uint RAR_OM_LIST = 0;
    private const uint RAR_OM_EXTRACT = 1;
    private const uint RAR_OM_LIST_INCSPLIT = 2;

    private const int RAR_SKIP = 0;
    private const int RAR_TEST = 1;
    private const int RAR_EXTRACT = 2;

    private const int ERAR_SUCCESS = 0;
    private const int ERAR_END_ARCHIVE = 10;
    private const int ERAR_NO_MEMORY = 11;
    private const int ERAR_BAD_DATA = 12;
    private const int ERAR_BAD_ARCHIVE = 13;
    private const int ERAR_UNKNOWN_FORMAT = 14;
    private const int ERAR_EOPEN = 15;
    private const int ERAR_ECREATE = 16;
    private const int ERAR_ECLOSE = 17;
    private const int ERAR_EREAD = 18;
    private const int ERAR_EWRITE = 19;
    private const int ERAR_BAD_PASSWORD = 24;
    private const int ERAR_MISSING_PASSWORD = 25;

    private const uint ROADF_ENCHEADERS = 0x0080;
    private const uint RHDF_ENCRYPTED = 0x04;
    private const uint RHDF_DIRECTORY = 0x20;

    private const uint UCM_PROCESSDATA = 1;
    private const uint UCM_NEEDPASSWORD = 2;
    private const uint UCM_NEEDPASSWORDW = 4;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int UnrarCallbackDelegate(uint msg, nint userData, nint p1, nint p2);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDllVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint OpenArchiveExDelegate(ref RAROpenArchiveDataEx archiveData);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseArchiveDelegate(nint hArcData);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ReadHeaderExDelegate(nint hArcData, ref RARHeaderDataEx headerData);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ProcessFileWDelegate(nint hArcData, int operation,
        [MarshalAs(UnmanagedType.LPWStr)] string? destPath,
        [MarshalAs(UnmanagedType.LPWStr)] string? destName);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void SetCallbackDelegate(nint hArcData, UnrarCallbackDelegate callback, nint userData);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RAROpenArchiveDataEx
    {
        public nint ArcName;
        public nint ArcNameW;
        public uint OpenMode;
        public uint OpenResult;
        public nint CmtBuf;
        public uint CmtBufSize;
        public uint CmtSize;
        public uint CmtState;
        public uint Flags;
        public nint Callback;
        public nint UserData;
        public uint OpFlags;
        public nint CmtBufW;
        public nint MarkOfTheWeb;
        public fixed uint Reserved[23];
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct RARHeaderDataEx
    {
        public fixed byte ArcName[1024];
        public fixed ushort ArcNameW[1024];
        public fixed byte FileName[1024];
        public fixed ushort FileNameW[1024];
        public uint Flags;
        public uint PackSize;
        public uint PackSizeHigh;
        public uint UnpSize;
        public uint UnpSizeHigh;
        public uint HostOS;
        public uint FileCRC;
        public uint FileTime;
        public uint UnpVer;
        public uint Method;
        public uint FileAttr;
        public nint CmtBuf;
        public uint CmtBufSize;
        public uint CmtSize;
        public uint CmtState;
        public uint DictSize;
        public uint HashType;
        public fixed byte Hash[32];
        public uint RedirType;
        public nint RedirName;
        public uint RedirNameSize;
        public uint DirTarget;
        public uint MtimeLow;
        public uint MtimeHigh;
        public uint CtimeLow;
        public uint CtimeHigh;
        public uint AtimeLow;
        public uint AtimeHigh;
        public nint ArcNameEx;
        public uint ArcNameExSize;
        public nint FileNameEx;
        public uint FileNameExSize;
        public fixed uint Reserved[982];
    }

    private readonly nint _libHandle;
    private readonly OpenArchiveExDelegate? _openArchiveEx;
    private readonly CloseArchiveDelegate? _closeArchive;
    private readonly ReadHeaderExDelegate? _readHeaderEx;
    private readonly ProcessFileWDelegate? _processFileW;
    private readonly SetCallbackDelegate? _setCallback;

    public string? DllPath { get; }
    public bool Available { get; }
    public int ApiVersion { get; }
    public string Version => Available ? $"UnRAR64 (API v{ApiVersion})" : "UnRAR 不可用";

    public UnRarEngine(string? customDir = null)
    {
        DllPath = ResolveDll(customDir);
        if (DllPath is null) return;

        if (!NativeLibrary.TryLoad(DllPath, out _libHandle)) return;

        try
        {
            _openArchiveEx = GetExport<OpenArchiveExDelegate>("RAROpenArchiveEx");
            _closeArchive = GetExport<CloseArchiveDelegate>("RARCloseArchive");
            _readHeaderEx = GetExport<ReadHeaderExDelegate>("RARReadHeaderEx");
            _processFileW = GetExport<ProcessFileWDelegate>("RARProcessFileW");
            _setCallback = GetExport<SetCallbackDelegate>("RARSetCallback");
            var getVer = GetExport<GetDllVersionDelegate>("RARGetDllVersion");
            ApiVersion = getVer();
            Available = true;
        }
        catch
        {
            NativeLibrary.Free(_libHandle);
            _libHandle = 0;
            Available = false;
        }
    }

    private T GetExport<T>(string name) where T : Delegate
    {
        nint ptr = NativeLibrary.GetExport(_libHandle, name);
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    public async Task<ListResult?> TryListAsync(string archivePath, string? password, string engineVersionBanner, CancellationToken ct)
    {
        if (!Available) return null;

        return await Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var entries = new List<ArchiveEntryInfo>();
            bool headerEncrypted = false;
            bool passwordPrompted = false;

            UnrarCallbackDelegate cb = (msg, _, p1, p2) =>
            {
                if (ct.IsCancellationRequested) return -1;
                if (msg == UCM_NEEDPASSWORDW)
                {
                    passwordPrompted = true;
                    if (string.IsNullOrEmpty(password)) return -1;
                    WritePasswordW(p1, (int)p2, password);
                    return 1;
                }
                if (msg == UCM_NEEDPASSWORD)
                {
                    passwordPrompted = true;
                    return -1;
                }
                return 1;
            };

            nint arcNamePtr = Marshal.StringToHGlobalUni(archivePath);
            nint hArc = 0;
            try
            {
                var openData = new RAROpenArchiveDataEx
                {
                    ArcNameW = arcNamePtr,
                    OpenMode = RAR_OM_LIST,
                    Callback = Marshal.GetFunctionPointerForDelegate(cb),
                };

                hArc = _openArchiveEx!(ref openData);
                if (hArc == 0 || openData.OpenResult != ERAR_SUCCESS)
                {
                    ThrowMappedError("读取 RAR 归档", (int)openData.OpenResult, passwordPrompted, password);
                }

                headerEncrypted = (openData.Flags & ROADF_ENCHEADERS) != 0;
                _setCallback!(hArc, cb, 0);

                var header = new RARHeaderDataEx();
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int rh = _readHeaderEx!(hArc, ref header);
                    if (rh == ERAR_END_ARCHIVE) break;
                    if (rh != ERAR_SUCCESS)
                    {
                        ThrowMappedError("读取 RAR 条目头", rh, passwordPrompted, password);
                    }

                    string rawName;
                    unsafe { rawName = ReadFixedUnicodeString(header.FileNameW, 1024).Replace('\\', '/'); }
                    bool isDir = (header.Flags & RHDF_DIRECTORY) != 0 || rawName.EndsWith("/", StringComparison.Ordinal);
                    string norm = rawName.TrimEnd('/');
                    long size = ((long)header.UnpSizeHigh << 32) | header.UnpSize;
                    long packed = ((long)header.PackSizeHigh << 32) | header.PackSize;
                    bool enc = headerEncrypted || (header.Flags & RHDF_ENCRYPTED) != 0;

                    if (!string.IsNullOrEmpty(norm))
                    {
                        entries.Add(new ArchiveEntryInfo
                        {
                            Path = norm,
                            IsDirectory = isDir,
                            Size = isDir ? 0 : size,
                            CompressedSize = isDir ? 0 : packed,
                            Modified = DecodeRarTime(header.MtimeLow, header.MtimeHigh, header.FileTime),
                            Encrypted = enc,
                            Method = FormatMethod(header.Method, header.UnpVer),
                            Crc = isDir ? null : header.FileCRC.ToString("X8"),
                        });
                    }

                    int pf = _processFileW!(hArc, RAR_SKIP, null, null);
                    if (pf != ERAR_SUCCESS && pf != ERAR_END_ARCHIVE)
                    {
                        ThrowMappedError("遍历 RAR 条目", pf, passwordPrompted, password);
                    }
                }

                GC.KeepAlive(cb);
                return new ListResult
                {
                    ArchivePath = archivePath,
                    Format = ArchiveFormat.Rar,
                    Entries = entries,
                    IsEncrypted = headerEncrypted || entries.Any(e => e.Encrypted),
                    Elapsed = sw.Elapsed,
                    EngineVersion = engineVersionBanner,
                };
            }
            finally
            {
                if (hArc != 0) _closeArchive!(hArc);
                Marshal.FreeHGlobal(arcNamePtr);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<ExtractResult?> TryExtractAsync(
        string archivePath,
        ExtractOptions options,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        if (!Available) return null;

        // 先列全包做 PathGuard 安全校验（落盘前拦截目录穿越 / ADS / 非法路径）
        ListResult? listing = await TryListAsync(archivePath, options.Password, Version, ct).ConfigureAwait(false);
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

            var selectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (ArchiveEntryInfo e in listing.Entries)
            {
                if (requested is null || requested.Any(sel => IsUnder(e.Path, sel)))
                {
                    selectedSet.Add(e.Path);
                    if (!e.IsDirectory) totalBytes += e.Size;
                }
            }

            if (requested is not null && selectedSet.Count == 0)
                throw new ArchiveException("归档中未找到要解压的条目。");

            NativeZipEngine.CheckFreeSpace(dest, totalBytes);
            if (options.CreateDestination)
                Directory.CreateDirectory(PathGuard.Extended(dest));
            else if (!Directory.Exists(PathGuard.Extended(dest)))
                throw new ArchiveException($"解压目标目录不存在：{dest}");

            progress?.Report(new ProgressInfo { Percent = 0, BytesTotal = totalBytes, Phase = "解压" });

            long bytesDone = 0;
            int filesExtracted = 0;
            long lastReport = 0;
            string? currentItem = null;
            bool passwordPrompted = false;

            UnrarCallbackDelegate cb = (msg, _, p1, p2) =>
            {
                if (ct.IsCancellationRequested) return -1;
                if (msg == UCM_NEEDPASSWORDW)
                {
                    passwordPrompted = true;
                    if (string.IsNullOrEmpty(options.Password)) return -1;
                    WritePasswordW(p1, (int)p2, options.Password);
                    return 1;
                }
                if (msg == UCM_PROCESSDATA)
                {
                    long chunk = p2;
                    if (chunk > 0)
                    {
                        bytesDone += chunk;
                        long now = sw.ElapsedMilliseconds;
                        if (progress is not null && now - lastReport >= 80)
                        {
                            lastReport = now;
                            double pct = totalBytes > 0 ? Math.Min(99.0, bytesDone * 100.0 / totalBytes) : -1;
                            double speed = sw.Elapsed.TotalSeconds > 0 ? bytesDone / sw.Elapsed.TotalSeconds : 0;
                            progress.Report(new ProgressInfo
                            {
                                Percent = pct,
                                CurrentItem = currentItem,
                                BytesDone = bytesDone,
                                BytesTotal = totalBytes,
                                SpeedBytesPerSecond = speed,
                                Phase = "解压",
                            });
                        }
                    }
                    return 1;
                }
                return 1;
            };

            nint arcNamePtr = Marshal.StringToHGlobalUni(archivePath);
            nint hArc = 0;
            try
            {
                var openData = new RAROpenArchiveDataEx
                {
                    ArcNameW = arcNamePtr,
                    OpenMode = RAR_OM_EXTRACT,
                    Callback = Marshal.GetFunctionPointerForDelegate(cb),
                };

                hArc = _openArchiveEx!(ref openData);
                if (hArc == 0 || openData.OpenResult != ERAR_SUCCESS)
                    ThrowMappedError("打开 RAR 归档", (int)openData.OpenResult, passwordPrompted, options.Password);

                _setCallback!(hArc, cb, 0);

                var header = new RARHeaderDataEx();
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int rh = _readHeaderEx!(hArc, ref header);
                    if (rh == ERAR_END_ARCHIVE) break;
                    if (rh != ERAR_SUCCESS)
                        ThrowMappedError("读取 RAR 条目头", rh, passwordPrompted, options.Password);

                    string rawName;
                    unsafe { rawName = ReadFixedUnicodeString(header.FileNameW, 1024).Replace('\\', '/'); }
                    bool isDir = (header.Flags & RHDF_DIRECTORY) != 0 || rawName.EndsWith("/", StringComparison.Ordinal);
                    string norm = rawName.TrimEnd('/');
                    currentItem = norm;

                    if (string.IsNullOrEmpty(norm) || !selectedSet.Contains(norm))
                    {
                        int sk = _processFileW!(hArc, RAR_SKIP, null, null);
                        if (sk != ERAR_SUCCESS && sk != ERAR_END_ARCHIVE)
                            ThrowMappedError("跳过 RAR 条目", sk, passwordPrompted, options.Password);
                        continue;
                    }

                    string mappedTarget = targetMap[norm];
                    if (isDir)
                    {
                        if (preserve) Directory.CreateDirectory(PathGuard.Extended(mappedTarget));
                        _processFileW!(hArc, RAR_SKIP, null, null);
                        continue;
                    }

                    string finalTarget = NativeZipEngine.ResolveConflict(mappedTarget, options.Overwrite, out bool skip);
                    if (skip)
                    {
                        _processFileW!(hArc, RAR_SKIP, null, null);
                        continue;
                    }

                    string? parent = Path.GetDirectoryName(finalTarget);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(PathGuard.Extended(parent));

                    int pf = _processFileW!(hArc, RAR_EXTRACT, null, PathGuard.Extended(finalTarget));
                    if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                    if (pf != ERAR_SUCCESS)
                        ThrowMappedError($"解压 RAR 条目 {norm}", pf, passwordPrompted, options.Password);

                    filesExtracted++;
                }

                GC.KeepAlive(cb);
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
            }
            finally
            {
                if (hArc != 0) _closeArchive!(hArc);
                Marshal.FreeHGlobal(arcNamePtr);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool?> TryTestAsync(
        string archivePath,
        string? password,
        IProgress<ProgressInfo>? progress,
        CancellationToken ct)
    {
        if (!Available) return null;

        return await Task.Run<bool?>(() =>
        {
            bool passwordPrompted = false;

            UnrarCallbackDelegate cb = (msg, _, p1, p2) =>
            {
                if (ct.IsCancellationRequested) return -1;
                if (msg == UCM_NEEDPASSWORDW)
                {
                    passwordPrompted = true;
                    if (string.IsNullOrEmpty(password)) return -1;
                    WritePasswordW(p1, (int)p2, password);
                    return 1;
                }
                return 1;
            };

            nint arcNamePtr = Marshal.StringToHGlobalUni(archivePath);
            nint hArc = 0;
            try
            {
                var openData = new RAROpenArchiveDataEx
                {
                    ArcNameW = arcNamePtr,
                    OpenMode = RAR_OM_EXTRACT,
                    Callback = Marshal.GetFunctionPointerForDelegate(cb),
                };

                hArc = _openArchiveEx!(ref openData);
                if (hArc == 0 || openData.OpenResult != ERAR_SUCCESS)
                    ThrowMappedError("测试 RAR", (int)openData.OpenResult, passwordPrompted, password);

                _setCallback!(hArc, cb, 0);
                var header = new RARHeaderDataEx();
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int rh = _readHeaderEx!(hArc, ref header);
                    if (rh == ERAR_END_ARCHIVE) break;
                    if (rh != ERAR_SUCCESS)
                        ThrowMappedError("测试 RAR", rh, passwordPrompted, password);

                    int pf = _processFileW!(hArc, RAR_TEST, null, null);
                    if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                    if (pf != ERAR_SUCCESS)
                        ThrowMappedError("校验 RAR 条目", pf, passwordPrompted, password);
                }

                GC.KeepAlive(cb);
                progress?.Report(new ProgressInfo { Percent = 100, Phase = "完成" });
                return true;
            }
            finally
            {
                if (hArc != 0) _closeArchive!(hArc);
                Marshal.FreeHGlobal(arcNamePtr);
            }
        }, ct).ConfigureAwait(false);
    }

    // ── 辅助函数 ─────────────────────────────────────────────────────────────

    private static unsafe void WritePasswordW(nint destBuf, int maxChars, string password)
    {
        if (destBuf == 0 || maxChars <= 1) return;
        int copyLen = Math.Min(password.Length, maxChars - 1);
        ushort* dst = (ushort*)destBuf;
        for (int i = 0; i < copyLen; i++) dst[i] = password[i];
        dst[copyLen] = 0;
    }

    private static unsafe string ReadFixedUnicodeString(ushort* buf, int maxLen)
    {
        int len = 0;
        while (len < maxLen && buf[len] != 0) len++;
        return new string((char*)buf, 0, len);
    }

    private static DateTime? DecodeRarTime(uint mtimeLow, uint mtimeHigh, uint dosTime)
    {
        if (mtimeLow != 0 || mtimeHigh != 0)
        {
            long ft = ((long)mtimeHigh << 32) | mtimeLow;
            try { return DateTime.FromFileTime(ft); } catch { }
        }
        if (dosTime != 0)
        {
            try
            {
                int sec = (int)((dosTime & 0x1F) * 2);
                int min = (int)((dosTime >> 5) & 0x3F);
                int hour = (int)((dosTime >> 11) & 0x1F);
                int day = (int)((dosTime >> 16) & 0x1F);
                int mon = (int)((dosTime >> 21) & 0x0F);
                int year = (int)(((dosTime >> 25) & 0x7F) + 1980);
                return new DateTime(year, Math.Clamp(mon, 1, 12), Math.Clamp(day, 1, 31),
                    Math.Clamp(hour, 0, 23), Math.Clamp(min, 0, 59), Math.Clamp(sec, 0, 59));
            }
            catch { }
        }
        return null;
    }

    private static string FormatMethod(uint method, uint unpVer)
    {
        string m = method switch
        {
            0x30 => "Store",
            0x31 => "Fastest",
            0x32 => "Fast",
            0x33 => "Normal",
            0x34 => "Good",
            0x35 => "Best",
            _ => $"RAR({method:X2})",
        };
        return unpVer >= 50 ? $"RAR5/{m}" : $"RAR/{m}";
    }

    private static void ThrowMappedError(string op, int code, bool pwdPrompted, string? pwd)
        => throw new ArchiveException(FormatErrorMessage(op, code, pwdPrompted, pwd));

    private static string FormatErrorMessage(string op, int code, bool pwdPrompted, string? pwd)
    {
        if (code == ERAR_BAD_PASSWORD || code == ERAR_MISSING_PASSWORD || (pwdPrompted && string.IsNullOrEmpty(pwd)))
            return string.IsNullOrEmpty(pwd) ? $"{op}失败：该 RAR 归档已加密，请提供密码。" : $"{op}失败：密码错误。";

        return code switch
        {
            ERAR_BAD_DATA => $"{op}失败：归档数据损坏或 CRC 校验错误（也可能是密码错误）。",
            ERAR_BAD_ARCHIVE or ERAR_UNKNOWN_FORMAT => $"{op}失败：不是有效的 RAR 归档或文件已损坏。",
            ERAR_EOPEN => $"{op}失败：无法打开 RAR 文件（或缺少后续分卷）。",
            ERAR_NO_MEMORY => $"{op}失败：内存不足。",
            _ => $"{op}失败（UnRAR 错误码 {code}）。",
        };
    }

    private static string? ResolveDll(string? customDir)
    {
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            string p = Path.Combine(customDir, "UnRAR64.dll");
            if (File.Exists(p)) return Path.GetFullPath(p);
            string p2 = Path.Combine(customDir, "unrar", "UnRAR64.dll");
            if (File.Exists(p2)) return Path.GetFullPath(p2);
        }

        string baseDir = AppContext.BaseDirectory;
        string[] locals =
        {
            Path.Combine(baseDir, "Resources", "unrar", "UnRAR64.dll"),
            Path.Combine(baseDir, "unrar", "UnRAR64.dll"),
            Path.Combine(baseDir, "UnRAR64.dll"),
        };
        foreach (string c in locals)
            if (File.Exists(c)) return Path.GetFullPath(c);

        var dir = new DirectoryInfo(baseDir);
        for (int depth = 0; dir is not null && depth < 10; depth++, dir = dir.Parent)
        {
            string a = Path.Combine(dir.FullName, "Resources", "unrar", "UnRAR64.dll");
            if (File.Exists(a)) return Path.GetFullPath(a);
            string b = Path.Combine(dir.FullName, "src", "REAArchive", "Resources", "unrar", "UnRAR64.dll");
            if (File.Exists(b)) return Path.GetFullPath(b);
        }

        try
        {
            string? provisioned = EngineProvisioner.TryEnsureAddon("REAArchive.engine.UnRAR64.dll", "UnRAR64.dll");
            if (provisioned is not null && File.Exists(provisioned)) return provisioned;
        }
        catch { }

        return null;
    }
}
