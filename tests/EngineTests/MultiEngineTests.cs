// MultiEngineTests.cs — 多引擎整合专项自测（NativeZIP / GB18030 / UnRAR64 / libarchive / libzstd）

using System.IO.Compression;
using System.Text;
using REAArchive.Archive;

namespace EngineTests;

internal static class MultiEngineTests
{
    public static async Task RunAsync(ArchiveService svc)
    {
        Harness.Section("多引擎矩阵（NativeZIP + UnRAR64 + libarchive + libzstd）");

        Harness.Check("引擎版本含 7-Zip", svc.EngineVersion.Contains("7-Zip", StringComparison.OrdinalIgnoreCase), svc.EngineVersion);
        Harness.Check("引擎版本含 NativeZIP", svc.EngineVersion.Contains("NativeZIP", StringComparison.OrdinalIgnoreCase), svc.EngineVersion);
        Harness.Check("UnRAR64.dll 已加载就绪", svc.UnRarAvailable, svc.EngineVersion);
        Harness.Check("libzstd.dll 已加载就绪", svc.ZstdAvailable, svc.EngineVersion);
        Harness.Check("libarchive 已加载就绪", svc.LibArchiveAvailable, svc.EngineVersion);
        Harness.Check("CreatableFormats 含 TarZstd/Zstd",
            svc.CreatableFormats.Contains(ArchiveFormat.TarZstd) && svc.CreatableFormats.Contains(ArchiveFormat.Zstd));

        string work = Harness.NewDir("multi-engine");

        // 1) NativeZIP：含注释 + 中文 + 增删改
        string srcDir = Path.Combine(work, "src");
        Directory.CreateDirectory(Path.Combine(srcDir, "子目录"));
        File.WriteAllText(Path.Combine(srcDir, "hello.txt"), "hello native zip", Encoding.UTF8);
        File.WriteAllText(Path.Combine(srcDir, "子目录", "中文文档.txt"), "原生进程内 ZIP 内容", Encoding.UTF8);

        string zipPath = Path.Combine(work, "native.zip");
        await svc.CreateAsync(new CreateOptions
        {
            ArchivePath = zipPath,
            Format = ArchiveFormat.Zip,
            Level = 5,
            Comment = "REAArchive NativeZIP Comment",
            Sources = new[] { srcDir },
        });
        ListResult zList = await svc.ListAsync(zipPath, null);
        Harness.Check("NativeZIP 写入并回读注释", zList.Comment == "REAArchive NativeZIP Comment", $"Comment={zList.Comment}");
        Harness.Check("NativeZIP 列表文件数正确", zList.FileCount == 2, $"FileCount={zList.FileCount}");
        Harness.Check("NativeZIP 完整性测试通过", await svc.TestAsync(zipPath, null));

        // 2) NativeZIP GB18030 中文文件名（非 UTF-8 标志）无乱码探测
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding gb = Encoding.GetEncoding(54936);
        string gbkZip = Path.Combine(work, "gbk_legacy.zip");
        using (var fs = File.Create(gbkZip))
        using (var za = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: gb))
        {
            ZipArchiveEntry e = za.CreateEntry("测试目录/老式中文名.txt");
            using var sw = new StreamWriter(e.Open(), Encoding.UTF8);
            sw.Write("GBK_OK");
        }
        ListResult gbkList = await svc.ListAsync(gbkZip, null);
        Harness.Check("NativeZIP GB18030 中文名无乱码",
            gbkList.Entries.Any(e => e.Path == "测试目录/老式中文名.txt"),
            string.Join(",", gbkList.Entries.Select(e => e.Path)));
        string gbkOut = Path.Combine(work, "gbk_out");
        await svc.ExtractAsync(gbkZip, new ExtractOptions { Destination = gbkOut });
        string gbkExtracted = Path.Combine(gbkOut, "测试目录", "老式中文名.txt");
        Harness.Check("NativeZIP GB18030 解压落盘内容一致",
            File.Exists(gbkExtracted) && File.ReadAllText(gbkExtracted, Encoding.UTF8) == "GBK_OK");

        // 3) libzstd 单文件 .zst 往返
        string rawFile = Path.Combine(work, "sample.log");
        string payload = string.Concat(Enumerable.Repeat("REAArchive-ZSTD-Payload-2026\n", 2000));
        File.WriteAllText(rawFile, payload, Encoding.UTF8);
        string zstPath = Path.Combine(work, "sample.log.zst");

        await svc.CreateAsync(new CreateOptions
        {
            ArchivePath = zstPath,
            Format = ArchiveFormat.Zstd,
            Level = 5,
            Sources = new[] { rawFile },
        });
        Harness.Check("ZSTD 格式识别（扩展名）", svc.DetectFormat(zstPath) == ArchiveFormat.Zstd);
        string zstNoExt = Path.Combine(work, "sample_magic.bin");
        File.Copy(zstPath, zstNoExt, overwrite: true);
        Harness.Check("ZSTD 格式识别（魔数 28 B5 2F FD）", svc.DetectFormat(zstNoExt) == ArchiveFormat.Zstd);

        ListResult zstList = await svc.ListAsync(zstPath, null);
        Harness.Check("ZSTD 列表正常", zstList.Format == ArchiveFormat.Zstd && zstList.Entries.Count == 1);
        Harness.Check("ZSTD 完整性校验通过", await svc.TestAsync(zstPath, null));

        string zstOut = Path.Combine(work, "zst_out");
        await svc.ExtractAsync(zstPath, new ExtractOptions { Destination = zstOut });
        string zstExtracted = Path.Combine(zstOut, "sample.log");
        Harness.Check("ZSTD 解压内容字节一致",
            File.Exists(zstExtracted) && File.ReadAllText(zstExtracted, Encoding.UTF8) == payload);

        // 4) libzstd + System.Formats.Tar (.tar.zst) 多文件与目录往返
        string tzstPath = Path.Combine(work, "bundle.tar.zst");
        await svc.CreateAsync(new CreateOptions
        {
            ArchivePath = tzstPath,
            Format = ArchiveFormat.TarZstd,
            Level = 5,
            Sources = new[] { srcDir },
        });
        Harness.Check("TAR.ZST 格式识别", svc.DetectFormat(tzstPath) == ArchiveFormat.TarZstd);
        ListResult tzstList = await svc.ListAsync(tzstPath, null);
        Harness.Check("TAR.ZST 列表含 2 文件", tzstList.FileCount == 2, $"FileCount={tzstList.FileCount}");
        Harness.Check("TAR.ZST 完整性校验通过", await svc.TestAsync(tzstPath, null));

        string tzstOut = Path.Combine(work, "tzst_out");
        await svc.ExtractAsync(tzstPath, new ExtractOptions { Destination = tzstOut });
        Harness.Check("TAR.ZST 解压中文文件一致",
            File.ReadAllText(Path.Combine(tzstOut, "src", "子目录", "中文文档.txt"), Encoding.UTF8) == "原生进程内 ZIP 内容");

        // 5) 损坏的 .zst 应抛 ArchiveException
        string badZst = Path.Combine(work, "corrupt.zst");
        File.WriteAllBytes(badZst, new byte[] { 0x28, 0xB5, 0x2F, 0xFD, 0xFF, 0xFF, 0x00, 0x11 });
        bool threwOnBadZst = false;
        try { await svc.TestAsync(badZst, null); } catch (ArchiveException) { threwOnBadZst = true; }
        Harness.Check("损坏 ZSTD 校验抛 ArchiveException", threwOnBadZst);

        // 6) libarchive 进程内读取 TAR
        string tarPath = Path.Combine(work, "la_test.tar");
        await svc.CreateAsync(new CreateOptions
        {
            ArchivePath = tarPath,
            Format = ArchiveFormat.Tar,
            Sources = new[] { srcDir },
        });
        ListResult tarList = await svc.ListAsync(tarPath, null);
        Harness.Check("libarchive 进程内列出 TAR",
            tarList.FileCount == 2 && tarList.Entries.Any(e => e.Method.Contains("libarchive", StringComparison.OrdinalIgnoreCase)),
            string.Join(",", tarList.Entries.Select(e => $"{e.Path}({e.Method})")));

        // 7) UnRAR64.dll 异常 RAR 拦截
        string badRar = Path.Combine(work, "bad.rar");
        File.WriteAllBytes(badRar, "NOT_A_REAL_RAR_ARCHIVE_DATA"u8.ToArray());
        bool threwOnBadRar = false;
        try { await svc.ListAsync(badRar, null); } catch (ArchiveException) { threwOnBadRar = true; }
        Harness.Check("UnRAR64 损坏 RAR 返回中文 ArchiveException", threwOnBadRar);
    }
}
