using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FpsTune.Wpf.Services;
using Xunit;

namespace FpsTune.Wpf.Tests;

/// <summary>诊断包的隐私最小化、状态记录与原子覆盖语义。</summary>
public sealed class DiagnosticReportTests : IDisposable
{
    private readonly string _baseDir = Path.Combine(
        Path.GetTempPath(), "fpstune-diagnostic-tests-" + Guid.NewGuid().ToString("N"));

    public DiagnosticReportTests()
    {
        Directory.CreateDirectory(_baseDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_baseDir))
            Directory.Delete(_baseDir, recursive: true);
    }

    [Fact]
    public void Export_omits_raw_sensitive_files_and_records_machine_statuses()
    {
        // 这些文件只用于证明导出不会搬运原始内容；实现只检查存在性。
        // 判定存储已并入收益档案：诊断包记录 last-detect / gain-archive / 旧 verdicts 三个输入。
        File.WriteAllText(
            Path.Combine(_baseDir, "last-detect.json"),
            "{\"gamePath\":\"C:\\\\Users\\\\Aether\\\\Documents\\\\FPS Tune\\\\game.exe\",\"unc\":\"\\\\\\\\server\\\\share\\\\game.exe\"}",
            Encoding.UTF8);
        File.WriteAllText(
            Path.Combine(_baseDir, "gain-archive.json"),
            "{\"schemaVersion\":1,\"entries\":[]}",
            Encoding.UTF8);

        var target = Path.Combine(_baseDir, "out", "diagnostic.zip");
        var result = DiagnosticReportExporter.ExportTo(target, new DiagnosticSources(_baseDir));

        Assert.Equal(Path.GetFullPath(target), result);
        using var archive = ZipFile.OpenRead(result);
        var rawEntryNames = new[] { "detect.json" };
        Assert.DoesNotContain(archive.Entries, e => rawEntryNames.Contains(e.FullName, StringComparer.OrdinalIgnoreCase));

        var statusEntry = Assert.Single(archive.Entries, e => e.FullName == "diagnostic-input-status.json");
        using var statusReader = new StreamReader(statusEntry.Open(), Encoding.UTF8);
        using var status = JsonDocument.Parse(statusReader.ReadToEnd());
        var files = status.RootElement.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(3, files.Count);
        Assert.Equal(
            new[] { "last-detect.json", "gain-archive.json", "verdicts.json（旧判定存储，已停止写入）" },
            files.Select(x => x.GetProperty("source").GetString()).ToArray());
        Assert.Equal(
            new[] { "source-present-but-omitted-by-privacy", "source-present-but-omitted-by-privacy", "source-missing" },
            files.Select(x => x.GetProperty("status").GetString()).ToArray());

        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            var content = reader.ReadToEnd();
            Assert.DoesNotContain("C:\\Users\\Aether", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("C:\\Program Files\\FPS Tune", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\\\\server\\share", content, StringComparison.OrdinalIgnoreCase);
        }

        var reportEntry = Assert.Single(archive.Entries, e => e.FullName == "report.json");
        using var reportReader = new StreamReader(reportEntry.Open(), Encoding.UTF8);
        var report = reportReader.ReadToEnd();
        Assert.DoesNotContain("Aether", report, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("C:\\Users", report, StringComparison.OrdinalIgnoreCase);

        var markdownEntry = Assert.Single(archive.Entries, e => e.FullName == "概览.md");
        using var markdownReader = new StreamReader(markdownEntry.Open(), Encoding.UTF8);
        var markdown = markdownReader.ReadToEnd();
        Assert.DoesNotContain("Aether", markdown, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("C:\\Users", markdown, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Privacy_metadata_failures_are_not_reported_as_missing()
    {
        Assert.Equal("source-missing", DiagnosticReportExporter.ClassifyPrivacyMetadataException(new FileNotFoundException()));
        Assert.Equal("source-missing", DiagnosticReportExporter.ClassifyPrivacyMetadataException(new DirectoryNotFoundException()));
        Assert.Equal("metadata-check-failed", DiagnosticReportExporter.ClassifyPrivacyMetadataException(new UnauthorizedAccessException()));
        Assert.Equal("metadata-check-failed", DiagnosticReportExporter.ClassifyPrivacyMetadataException(new IOException()));

        File.WriteAllText(Path.Combine(_baseDir, "last-detect.json"), "{}", Encoding.UTF8);
        File.WriteAllText(Path.Combine(_baseDir, "gain-archive.json"), "{\"schemaVersion\":1,\"entries\":[]}", Encoding.UTF8);
        FileAttributes ReadMetadata(string path)
        {
            if (path.EndsWith("gain-archive.json", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("metadata denied");
            return File.GetAttributes(path);
        }

        var target = Path.Combine(_baseDir, "out", "metadata-status.zip");
        DiagnosticReportExporter.ExportTo(target, new DiagnosticSources(_baseDir) { ReadMetadata = ReadMetadata });

        using var archive = ZipFile.OpenRead(target);
        var statusEntry = Assert.Single(archive.Entries, e => e.FullName == "diagnostic-input-status.json");
        using var statusReader = new StreamReader(statusEntry.Open(), Encoding.UTF8);
        using var status = JsonDocument.Parse(statusReader.ReadToEnd());
        var history = status.RootElement.GetProperty("files").EnumerateArray()
            .Single(file => file.GetProperty("source").GetString() == "gain-archive.json");
        Assert.Equal("metadata-check-failed", history.GetProperty("status").GetString());
        Assert.Equal("metadata denied", history.GetProperty("message").GetString());
    }

    [Fact]
    public void Export_never_overwrites_existing_corrupt_archive_or_session_evidence()
    {
        var dir = Path.Combine(_baseDir, "sessions");
        Directory.CreateDirectory(dir);
        var session = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json");
        var archive = Path.Combine(_baseDir, "gain-archive.json");
        foreach (var path in new[] { session, archive })
        {
            File.WriteAllText(path, "{broken");
            File.WriteAllText(path + ".corrupt", "original evidence");
        }
        var result = DiagnosticReportExporter.ExportTo(Path.Combine(_baseDir, "preserved.zip"), new DiagnosticSources(_baseDir));
        using var zip = ZipFile.OpenRead(result);
        using var report = JsonDocument.Parse(Read(zip, "report.json"));
        Assert.Equal(1, report.RootElement.GetProperty("sessions").GetProperty("unreadable").GetInt32());
        Assert.True(report.RootElement.GetProperty("gainArchive").TryGetProperty("error", out _));
        foreach (var path in new[] { session, archive })
        {
            Assert.Equal("{broken", File.ReadAllText(path));
            Assert.Equal("original evidence", File.ReadAllText(path + ".corrupt"));
        }
    }

    [Fact]
    public void Export_shares_one_sample_and_recent_history_across_formats_even_without_the_catalog()
    {
        var at = new DateTime(2026, 7, 10, 9, 0, 0, DateTimeKind.Utc);
        var dir = Path.Combine(_baseDir, "sessions");
        Directory.CreateDirectory(dir);
        foreach (var i in new[] { 1, 6, 3, 4, 2, 7, 5 })
        {
            var time = at.AddMinutes(i);
            var session = new PerformanceSession(Guid.NewGuid().ToString("N"), "Run" + i, time, null, 1, 1,
                [new(time, 30, 40, i, 1024)]);
            File.WriteAllText(Path.Combine(dir, session.Id + ".json"), JsonSerializer.Serialize(session));
        }
        File.WriteAllText(Path.Combine(dir, "_active.json"), "not history");
        var reads = 0;
        MetricsSampler? sampler = null;
        var sources = new DiagnosticSources(_baseDir)
        {
            CreateSampler = () => sampler = new MetricsSampler(null, 1,
                () => new MetricSample(at, null, null, 40 + ++reads, null, null)),
            CatalogCount = () => throw new UnauthorizedAccessException("not-for-export")
        };
        for (int n = 1; n <= 2; n++)
        {
            var result = DiagnosticReportExporter.ExportTo(Path.Combine(_baseDir, "coherent.zip"), sources);
            Assert.Equal(n, reads);
            Assert.Throws<ObjectDisposedException>(() => sampler!.SampleOnce());
            using var zip = ZipFile.OpenRead(result);
            using var report = JsonDocument.Parse(Read(zip, "report.json"));
            var vram = report.RootElement.GetProperty("vram");
            Assert.Equal(40 + n, vram.GetProperty("gpuPercent").GetInt32());
            Assert.Equal(at, vram.GetProperty("sampledAt").GetDateTime());
            Assert.Equal("system-metrics", vram.GetProperty("source").GetString());
            var markdown = Read(zip, "概览.md");
            Assert.Contains($"{40 + n}%", markdown);
            Assert.DoesNotContain("not-for-export", markdown);
            var sessions = report.RootElement.GetProperty("sessions");
            Assert.Equal(0, sessions.GetProperty("unreadable").GetInt32());
            Assert.Equal(5, sessions.GetProperty("count").GetInt32());
            using var summary = JsonDocument.Parse(Read(zip, "sessions-summary.json"));
            var recent = sessions.GetProperty("recent").EnumerateArray().ToList();
            Assert.Equal(5, summary.RootElement.GetArrayLength());
            Assert.Equal(5, recent.Count);
            for (int i = 0; i < 5; i++)
            {
                var row = summary.RootElement[i];
                Assert.Equal($"Run{7 - i}", recent[i].GetProperty("Name").GetString());
                Assert.Contains($"Run{7 - i}", markdown);
                Assert.Equal(recent[i].GetProperty("Id").GetString(), row.GetProperty("Id").GetString());
                Assert.Equal(JsonValueKind.Null, row.GetProperty("EndedAt").ValueKind);
                Assert.Equal(1, row.GetProperty("Samples").GetInt32());
                Assert.Equal(7 - i, row.GetProperty("Summary").GetProperty("Gpu").GetProperty("Avg").GetInt32());
            }
        }
    }

    [Fact]
    public void Failed_probe_is_not_retried_and_does_not_remove_recovery_receipts()
    {
        var attempts = 0;
        var result = DiagnosticReportExporter.ExportTo(Path.Combine(_baseDir, "failure.zip"),
            new DiagnosticSources(_baseDir)
            {
                CreateSampler = () =>
                {
                    attempts++;
                    throw new IOException(@"C:\Users\Aether\Private\details.txt");
                }
            });
        Assert.Equal(1, attempts);
        using var zip = ZipFile.OpenRead(result);
        var json = Read(zip, "report.json");
        Assert.DoesNotContain("Aether", json);
        using var report = JsonDocument.Parse(json);
        Assert.True(report.RootElement.GetProperty("vram").TryGetProperty("error", out _));
        foreach (var file in new[] { "update-recovery.json", "operation-diagnostics.json" })
        {
            using var receipt = JsonDocument.Parse(Read(zip, file));
            Assert.Equal(JsonValueKind.Object, receipt.RootElement.ValueKind);
        }
    }

    private static string Read(ZipArchive zip, string file)
    {
        using var reader = new StreamReader(Assert.Single(zip.Entries, e => e.FullName == file).Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Existing_target_survives_failed_atomic_replacement()
    {
        var targetDir = Path.Combine(_baseDir, "overwrite");
        Directory.CreateDirectory(targetDir);
        var target = Path.Combine(targetDir, "diagnostic.zip");
        File.WriteAllText(target, "old archive", Encoding.UTF8);
        var missingStaging = Path.Combine(targetDir, "missing-staging.zip");

        Assert.ThrowsAny<IOException>(() =>
            DiagnosticReportExporter.MoveArchiveAtomically(missingStaging, target));
        Assert.Equal("old archive", File.ReadAllText(target, Encoding.UTF8));
    }
}
