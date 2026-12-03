using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using StorageSense.Core;

namespace StorageSense.Qa;

internal static class Program
{
    private static string _root = "";
    private static int _passed;
    private static int _failed;
    private static int _skipped;
    private static string _rar = "";
    private static string _unrar = "";
    private static string _sevenZip = "";
    private static readonly List<string> Failures = new();

    private static async Task<int> Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        _root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Temp", "opencode", "ssqa-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(_root);
        Console.WriteLine("StorageSense QA");
        Console.WriteLine("root: " + _root);

        var tools = ToolLocator.Detect();
        _rar = tools.Rar ?? "";
        _unrar = tools.UnRar ?? "";
        var sevenZipCandidate = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Temp", "opencode", "7zr.exe");
        _sevenZip = File.Exists(sevenZipCandidate) ? sevenZipCandidate : tools.SevenZip ?? "";
        Console.WriteLine($"WinRAR: {(string.IsNullOrEmpty(_rar) ? "missing" : _rar)}");
        Console.WriteLine($"UnRAR:  {(string.IsNullOrEmpty(_unrar) ? "missing" : _unrar)}");
        Console.WriteLine($"7-Zip:  {(string.IsNullOrEmpty(_sevenZip) ? "missing" : _sevenZip)}");
        Console.WriteLine();

        await Run("path-policy", TestPathPolicy);
        await Run("installed-apps", TestInstalledApps);
        await Run("scanner-index", TestScannerAndIndex);
        await Run("folder-analyzer", TestFolderAnalyzer);
        await Run("duplicate-scan", TestDuplicates);
        await Run("deletion", TestDeletion);
        await Run("recycle-bin", TestRecycleBin);
        await Run("archive-resolver", TestArchiveResolver);
        await Run("zip-inspection", TestZip);
        await Run("rar-inspection", TestRar);
        await Run("multi-volume", TestMultiVolume);
        await Run("password-content", TestPasswordContent);
        await Run("password-headers", TestHeaderEncrypted);
        await Run("sevenzip", TestSevenZip);
        await Run("verification-levels", TestVerificationLevels);
        await Run("removal-guards", TestRemovalGuards);
        await Run("recovery-switch", TestRecoverySwitch);
        await Run("recovery-automatic", TestRecoveryAutomatic);
        await Run("recovery-confirmation", TestRecoveryConfirmation);
        await Run("recovery-deny", TestRecoveryDeny);
        await Run("extracted-copy-removal", TestExtractedCopyRemoval);

        Console.WriteLine();
        Console.WriteLine($"PASS {_passed}   FAIL {_failed}   SKIP {_skipped}");
        if (_failed > 0)
        {
            Console.WriteLine();
            foreach (var failure in Failures) Console.WriteLine("FAILED: " + failure);
            return 1;
        }
        return 0;
    }

    private static async Task Run(string name, Func<Task> body)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            await body();
            _passed++;
            Console.WriteLine($"PASS  {name,-28} {watch.ElapsedMilliseconds,6} ms");
        }
        catch (SkipException ex)
        {
            _skipped++;
            Console.WriteLine($"SKIP  {name,-28} {ex.Message}");
        }
        catch (Exception ex)
        {
            _failed++;
            Failures.Add($"{name}: {ex.Message}");
            Console.WriteLine($"FAIL  {name,-28} {watch.ElapsedMilliseconds,6} ms");
            Console.WriteLine("      " + ex.Message.Replace("\n", "\n      "));
        }
    }

    private sealed class SkipException(string message) : Exception(message);

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void AssertEqual<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: expected {expected}, got {actual}");
    }

    private static string Fixture(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WriteFile(string path, int bytes, int seed)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var buffer = new byte[bytes];
        new Random(seed).NextBytes(buffer);
        File.WriteAllBytes(path, buffer);
        return path;
    }

    private static (int ExitCode, string Output) RunTool(string exe, string workdir, params string[] args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workdir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit(120_000);
        return (process.ExitCode, stdout + stderr);
    }

    private static async Task TestPathPolicy()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert(PathPolicy.IsHardProtected(Path.Combine(windows, "System32")), "Windows must be protected");
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert(PathPolicy.IsHardProtected(Path.Combine(programFiles, "SomeApp")), "Program Files must be protected");
        Assert(PathPolicy.IsHardProtected(Path.Combine(_root, "pagefile.sys")), "pagefile.sys must be protected");

        var file = WriteFile(Path.Combine(Fixture("policy"), "normal.bin"), 64, 1);
        Assert(PathPolicy.IsValidDeleteTarget(file), "A normal temp file must be a valid delete target");
        Assert(!PathPolicy.IsValidDeleteTarget(Path.Combine(windows, "System32", "kernel32.dll")),
            "A system DLL must not be a valid delete target");
        Assert(PathPolicy.IsUnder(@"C:\Users\A\Downloads\x.zip", @"C:\Users\A\Downloads"), "Path containment failed");
        Assert(!PathPolicy.IsUnder(@"C:\Users\AB\x.zip", @"C:\Users\A"), "Prefix containment false positive");
        Assert(ArchiveNames.IsSafeEntryPath(@"folder\file.txt"), "Safe entry path rejected");
        Assert(!ArchiveNames.IsSafeEntryPath(@"..\evil.txt"), "Traversal path accepted");
        Assert(!ArchiveNames.IsSafeEntryPath(@"C:\evil.txt"), "Absolute path accepted");
        await Task.CompletedTask;
    }

    private static async Task TestInstalledApps()
    {
        var service = new InstalledAppsService();
        var apps = await service.GetAppsAsync(computeSizes: false, CancellationToken.None);
        Assert(apps.Count > 0, "No installed applications were read from the registry");
        Assert(apps.All(a => !string.IsNullOrWhiteSpace(a.Name)), "An app record has no name");
    }

    private static async Task TestScannerAndIndex()
    {
        var root = Fixture("scan");
        WriteFile(Path.Combine(root, "alpha", "one.bin"), 12_288, 10);
        WriteFile(Path.Combine(root, "alpha", "nested", "two.bin"), 8_192, 11);
        WriteFile(Path.Combine(root, "beta", "three.bin"), 4_096, 12);

        using var db = new IndexDatabase(Path.Combine(_root, "scan-index.db"));
        var scanner = new StorageScanner(db);
        var result = await scanner.ScanAsync(
            new ScanOptions { Roots = new[] { root } },
            null,
            CancellationToken.None);

        AssertEqual(3L, result.Files, "indexed file count");
        AssertEqual(24_576L, result.Bytes, "indexed byte total");
        var state = db.GetRoot(root);
        Assert(state is not null, "root state missing");
        AssertEqual(3L, state!.Files, "root file count");
        AssertEqual(24_576L, state.Bytes, "root byte count");

        var alpha = db.GetDirectory(Path.Combine(root, "alpha"));
        Assert(alpha is not null, "alpha folder missing");
        AssertEqual(20_480L, alpha!.TotalSize, "alpha total size");
        AssertEqual(2L, alpha.FileCount, "alpha recursive file count");
        AssertEqual(1L, alpha.SubdirCount, "alpha recursive subdir count");

        var subdirs = db.GetSubdirectories(root);
        AssertEqual(2, subdirs.Count, "top-level folder count");
        var largest = db.GetLargestDirectories(10);
        Assert(largest.Count >= 2, "largest directory query returned too few rows");
        Assert(largest[0].TotalSize >= largest[1].TotalSize, "directory ordering is wrong");

        var search = db.SearchFiles("two", root, null, 0, null, null, "size", false);
        AssertEqual(1, search.Count, "search result count");
        Assert(search[0].Name == "two.bin", "search returned the wrong file");

        await Task.CompletedTask;
    }

    private static async Task TestFolderAnalyzer()
    {
        var root = Fixture("analyze");
        WriteFile(Path.Combine(root, "a", "x.bin"), 1_000, 20);
        WriteFile(Path.Combine(root, "a", "b", "y.bin"), 2_000, 21);
        var result = await FolderAnalyzer.ComputeAsync(root, null, CancellationToken.None);
        AssertEqual(3_000L, result.Bytes, "analyzer byte total");
        AssertEqual(2L, result.Files, "analyzer file total");
        Assert(!result.Cancelled, "analyzer unexpectedly cancelled");
    }

    private static async Task TestDuplicates()
    {
        var root = Fixture("dup");
        var payload = new byte[1_200_000];
        new Random(7).NextBytes(payload);
        var first = Path.Combine(root, "keep", "original.bin");
        var second = Path.Combine(root, "copy", "duplicate.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(first)!);
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllBytes(first, payload);
        File.WriteAllBytes(second, payload);

        var sameOne = Path.Combine(root, "name", "one", "photo.jpg");
        var sameTwo = Path.Combine(root, "name", "two", "photo.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(sameOne)!);
        Directory.CreateDirectory(Path.GetDirectoryName(sameTwo)!);
        File.WriteAllBytes(sameOne, Enumerable.Repeat((byte)0x41, 4_096).ToArray());
        File.WriteAllBytes(sameTwo, Enumerable.Repeat((byte)0x42, 4_096).ToArray());

        using var db = new IndexDatabase(Path.Combine(_root, "dup-index.db"));
        var finder = new DuplicateFinder(db);
        var result = await finder.ScanAsync(new DuplicateScanOptions
        {
            Roots = new[] { root },
            MinSizeBytes = 1_024,
            IncludeProtectedPaths = true
        }, null, CancellationToken.None);

        AssertEqual(1, result.Groups.Count, "duplicate group count (same name must not group)");
        var group = result.Groups[0];
        AssertEqual(2, group.Files.Count, "files in duplicate group");
        AssertEqual(1_200_000L, group.Size, "duplicate size");
        AssertEqual(1_200_000L, group.ReclaimableBytes, "reclaimable bytes");

        var candidates = DuplicateFinder.SelectSafeDeletionCandidates(group);
        AssertEqual(1, candidates.Count, "safe candidate count");
        Assert(candidates.Count == group.Files.Count - 1, "safe selection must always preserve one copy");

        var hashes = group.Files.Select(f => HashUtil.FullHash(f.Path)).Distinct().Count();
        AssertEqual(1, hashes, "identical contents hashed differently");
        var quickA = HashUtil.QuickHash(first);
        var quickB = HashUtil.QuickHash(second);
        AssertEqual(quickA, quickB, "quick hash mismatch for identical files");
        await Task.CompletedTask;
    }

    private static async Task TestDeletion()
    {
        var folder = Fixture("delete");
        var one = WriteFile(Path.Combine(folder, "one.bin"), 1_024, 30);
        var two = WriteFile(Path.Combine(folder, "two.bin"), 2_048, 31);
        var report = await FileDeleter.DeleteFilesAsync(
            new[] { (one, 1_024L), (two, 2_048L) },
            useRecycleBin: false,
            allowAutoProtected: false,
            progress: null,
            CancellationToken.None);
        AssertEqual(2, report.Succeeded, "permanent delete success count");
        AssertEqual(0, report.Failed, "permanent delete failure count");
        AssertEqual(3_072L, report.ReclaimedBytes, "reclaimed bytes");
        Assert(!File.Exists(one) && !File.Exists(two), "files still exist after deletion");

        var dir = Path.Combine(folder, "tree");
        WriteFile(Path.Combine(dir, "inner", "file.bin"), 4_096, 32);
        var dirReport = await FileDeleter.DeleteDirectoryAsync(dir, 4_096, false, null, CancellationToken.None);
        Assert(dirReport.AllSucceeded, "directory deletion failed: " + dirReport.Items.FirstOrDefault()?.Error);
        Assert(!Directory.Exists(dir), "directory still exists after deletion");
    }

    private static async Task TestRecycleBin()
    {
        var folder = Fixture("recycle");
        var file = WriteFile(Path.Combine(folder, "storage-sense-qa-please-ignore.bin"), 512, 33);
        var report = await FileDeleter.DeleteFilesAsync(
            new[] { (file, 512L) }, useRecycleBin: true, allowAutoProtected: false, null, CancellationToken.None);
        Assert(report.AllSucceeded, "recycle operation failed: " + report.Items.FirstOrDefault()?.Error);
        Assert(!File.Exists(file), "file still present after recycle");
        AssertEqual(0L, report.ReclaimedBytes, "recycled bytes must not count as reclaimed");
    }

    private static async Task TestArchiveResolver()
    {
        var folder = Fixture("resolve");
        WriteFile(Path.Combine(folder, "movie.part1.rar"), 16, 40);
        WriteFile(Path.Combine(folder, "movie.part2.rar"), 16, 41);
        WriteFile(Path.Combine(folder, "movie.part3.rar"), 16, 42);
        WriteFile(Path.Combine(folder, "old.rar"), 16, 43);
        WriteFile(Path.Combine(folder, "old.r00"), 16, 44);
        WriteFile(Path.Combine(folder, "old.r01"), 16, 45);
        WriteFile(Path.Combine(folder, "solo.zip"), 16, 46);

        var sets = ArchiveSetResolver.Resolve(Directory.GetFiles(folder));
        var movie = sets.SingleOrDefault(s => s.DisplayName.StartsWith("movie.part1"));
        Assert(movie is not null, "part-volume set not resolved");
        AssertEqual(3, movie!.Volumes.Count, "part-volume count");
        AssertEqual(".rar", movie.Extension, "part-volume extension");
        Assert(movie.NamingContiguous, "complete part set flagged as discontinuous");

        var old = sets.SingleOrDefault(s => s.DisplayName.Equals("old.rar", StringComparison.OrdinalIgnoreCase));
        Assert(old is not null, "classic volume set not resolved");
        AssertEqual(3, old!.Volumes.Count, "classic volume count");
        Assert(old.NamingContiguous, "complete classic set flagged as discontinuous");

        var solo = sets.SingleOrDefault(s => s.DisplayName == "solo.zip");
        Assert(solo is not null, "single zip not resolved");
        AssertEqual(1, solo!.Volumes.Count, "single zip volume count");

        var gap = Fixture("resolve-gap");
        WriteFile(Path.Combine(gap, "gap.part1.rar"), 16, 47);
        WriteFile(Path.Combine(gap, "gap.part3.rar"), 16, 48);
        var gapSets = ArchiveSetResolver.Resolve(Directory.GetFiles(gap));
        AssertEqual(1, gapSets.Count, "gap set count");
        Assert(!gapSets[0].NamingContiguous, "numbered gap not detected");
        await Task.CompletedTask;
    }

    private static async Task TestZip()
    {
        var source = Fixture("zip-src");
        WriteFile(Path.Combine(source, "notes.txt"), 300, 50);
        WriteFile(Path.Combine(source, "inner", "image.bin"), 2_000, 51);
        var archivePath = Path.Combine(_root, "zip-src.zip");
        if (File.Exists(archivePath)) File.Delete(archivePath);
        ZipFile.CreateFromDirectory(source, archivePath, CompressionLevel.Optimal, includeBaseDirectory: false);

        var sets = ArchiveSetResolver.Resolve(new[] { archivePath });
        AssertEqual(1, sets.Count, "zip set count");
        var listing = await new ArchiveListingService().ListAsync(sets[0], null, CancellationToken.None);
        AssertEqual(2L, listing.TotalFiles, "zip file entries");
        Assert(listing.CrcComparable, "zip CRCs should be comparable");
        AssertEqual(ArchiveFormat.Zip, sets[0].Format, "zip format");

        var extract = Fixture("zip-extract");
        ZipFile.ExtractToDirectory(archivePath, extract, overwriteFiles: true);
        var inspection = await new ArchiveInspector().InspectAsync(sets[0], true, extract, null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Extracted, inspection.Status, "zip inspection status");
        AssertEqual(VerificationLevel.Checksums, inspection.Level, "zip verification level");

        File.AppendAllText(Path.Combine(extract, "notes.txt"), "changed");
        var modified = await new ArchiveInspector().InspectAsync(sets[0], true, extract, null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Modified, modified.Status, "modified zip detection");

        File.WriteAllText(Path.Combine(extract, "notes.txt"), "restored");
        ZipFile.ExtractToDirectory(archivePath, extract, overwriteFiles: true);
        File.Delete(Path.Combine(extract, "inner", "image.bin"));
        var partial = await new ArchiveInspector().InspectAsync(sets[0], false, extract, null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Partial, partial.Status, "partial extraction detection");
    }

    private static void RequireRar()
    {
        if (string.IsNullOrEmpty(_rar) || string.IsNullOrEmpty(_unrar))
            throw new SkipException("WinRAR is not installed");
    }

    private static string CreateRar(string archiveName, string sourceRelative, string workdir, params string[] extra)
    {
        var args = new List<string> { "a", "-idq", "-r" };
        args.AddRange(extra);
        args.Add(archiveName);
        args.Add(sourceRelative);
        var (exit, output) = RunTool(_rar, workdir, args.ToArray());
        if (exit != 0) throw new Exception($"Rar.exe failed ({exit}): {output}");
        return Path.Combine(workdir, archiveName);
    }

    private static void ExtractRar(string archive, string destination, string? password = null)
    {
        Directory.CreateDirectory(destination);
        var args = new List<string> { "x", "-idq", "-y" };
        if (!string.IsNullOrEmpty(password)) args.Add("-p" + password);
        args.Add(archive);
        args.Add(destination + Path.DirectorySeparatorChar);
        var (exit, output) = RunTool(_unrar, Path.GetDirectoryName(destination)!, args.ToArray());
        if (exit != 0) throw new Exception($"UnRAR.exe failed ({exit}): {output}");
    }

    private static async Task TestRar()
    {
        RequireRar();
        var work = Fixture("rar-work");
        WriteFile(Path.Combine(work, "src", "a.txt"), 512, 60);
        WriteFile(Path.Combine(work, "src", "nested", "b.bin"), 5_000, 61);
        var archive = CreateRar("sample.rar", "src", work);
        Assert(File.Exists(archive), "rar was not created");

        var set = ArchiveSetResolver.Resolve(new[] { archive }).Single();
        AssertEqual(ArchiveFormat.Rar, set.Format, "rar format");
        var listing = await new ArchiveListingService().ListAsync(set, null, CancellationToken.None);
        AssertEqual(2L, listing.TotalFiles, "rar file entries");
        Assert(listing.CrcComparable, "rar CRCs should be comparable");

        var extract = Path.Combine(_root, "rar-extract");
        ExtractRar(archive, extract);
        var inspection = await new ArchiveInspector().InspectAsync(set, true, extract,
            null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Extracted, inspection.Status, "rar inspection status");
        AssertEqual(VerificationLevel.Checksums, inspection.Level, "rar verification level");
    }

    private static async Task TestMultiVolume()
    {
        RequireRar();
        var work = Fixture("multi-work");
        var big = new byte[180_000];
        new Random(70).NextBytes(big);
        WriteFile(Path.Combine(work, "data", "note.txt"), 128, 71);
        File.WriteAllBytes(Path.Combine(work, "data", "random.bin"), big);
        CreateRar("vol.rar", "data", work, "-v50k");

        var parts = Directory.GetFiles(work, "vol.part*.rar").OrderBy(p => p).ToList();
        Assert(parts.Count >= 3, "multi-volume archive did not produce enough parts");
        var set = ArchiveSetResolver.Resolve(parts).Single();
        AssertEqual(parts.Count, set.Volumes.Count, "resolved volume count");
        Assert(set.IsMultiVolume, "set not marked multi-volume");

        var listing = await new ArchiveListingService().ListAsync(set, null, CancellationToken.None);
        Assert(listing.ListingComplete, "complete volume set listed as incomplete");
        AssertEqual(2L, listing.TotalFiles, "multi-volume file entries");

        var hidden = Path.Combine(work, "hidden");
        Directory.CreateDirectory(hidden);
        foreach (var part in parts.Take(parts.Count - 1)) File.Copy(part, Path.Combine(hidden, Path.GetFileName(part)));
        var missingSet = ArchiveSetResolver.Resolve(Directory.GetFiles(hidden)).Single();
        var missingListing = await new ArchiveListingService().ListAsync(missingSet, null, CancellationToken.None);
        Assert(!missingListing.ListingComplete, "missing final volume was not detected");
        var missingInspection = await new ArchiveInspector().InspectAsync(missingSet, false, null, null, CancellationToken.None);
        AssertEqual(ExtractionStatus.IncompleteSet, missingInspection.Status, "missing volume inspection status");

        var extract = Path.Combine(_root, "multi-extract");
        ExtractRar(set.FirstVolumePath, extract);
        var inspection = await new ArchiveInspector().InspectAsync(set, true, extract,
            null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Extracted, inspection.Status, "multi-volume inspection status");
        AssertEqual(VerificationLevel.Checksums, inspection.Level, "multi-volume verification level");
    }

    private static async Task TestPasswordContent()
    {
        RequireRar();
        var work = Fixture("pw-work");
        WriteFile(Path.Combine(work, "secret", "note.txt"), 256, 80);
        var archive = CreateRar("secret.rar", "secret", work, "-pqa-pass");
        var set = ArchiveSetResolver.Resolve(new[] { archive }).Single();
        var listing = await new ArchiveListingService().ListAsync(set, null, CancellationToken.None);
        Assert(listing.ContentEncrypted, "encrypted RAR content not flagged");
        Assert(!listing.CrcComparable, "encrypted RAR must not compare CRCs");

        var extract = Path.Combine(_root, "pw-extract");
        ExtractRar(archive, extract, "qa-pass");
        var inspection = await new ArchiveInspector().InspectAsync(set, true, extract,
            null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Extracted, inspection.Status, "encrypted archive extracted status");
        AssertEqual(VerificationLevel.Sizes, inspection.Level, "encrypted archive verification level");
        Assert(inspection.CanRemoveArchive, "size-verified encrypted archive should be removable with approval");

        var outcome = await new ArchiveRemovalService().RemoveAsync(set, inspection.ExtractedFolder,
            allowSizeOnly: false, allowAutoProtected: true, useRecycleBin: false, null, CancellationToken.None);
        Assert(!outcome.Removed, "size-only removal must be blocked when checksums are required");
        AssertEqual("size-only", outcome.BlockReason, "size-only block reason");
        Assert(File.Exists(archive), "blocked removal still deleted the archive");
    }

    private static async Task TestHeaderEncrypted()
    {
        RequireRar();
        var work = Fixture("hdr-work");
        WriteFile(Path.Combine(work, "hidden", "note.txt"), 256, 90);
        var archive = CreateRar("headers.rar", "hidden", work, "-hpqa-pass");
        var set = ArchiveSetResolver.Resolve(new[] { archive }).Single();
        var inspection = await new ArchiveInspector().InspectAsync(set, false, null, null, CancellationToken.None);
        AssertEqual(ExtractionStatus.PasswordProtected, inspection.Status, "header encrypted status");
        Assert(!inspection.CanRemoveArchive, "header-encrypted archive must never auto-remove");

        var outcome = await new ArchiveRemovalService().RemoveAsync(set, null,
            allowSizeOnly: true, allowAutoProtected: true, useRecycleBin: false, null, CancellationToken.None);
        Assert(!outcome.Removed, "header-encrypted archive was removed");
    }

    private static async Task TestSevenZip()
    {
        if (string.IsNullOrEmpty(_sevenZip)) throw new SkipException("7-Zip not available");
        var work = Fixture("7z-work");
        WriteFile(Path.Combine(work, "src", "alpha.txt"), 400, 100);
        WriteFile(Path.Combine(work, "src", "beta.bin"), 3_000, 101);
        var archive = Path.Combine(work, "bundle.7z");
        var (exit, output) = RunTool(_sevenZip, work, "a", archive, Path.Combine(work, "src"));
        if (exit != 0) throw new Exception($"7-Zip create failed: {output}");

        var set = ArchiveSetResolver.Resolve(new[] { archive }).Single();
        AssertEqual(ArchiveFormat.SevenZip, set.Format, "7z format");
        var listing = await new ArchiveListingService().ListAsync(set, null, CancellationToken.None);
        AssertEqual(2L, listing.TotalFiles, "7z file entries");

        var extract = Path.Combine(_root, "7z-extract");
        Directory.CreateDirectory(extract);
        var (xExit, xOutput) = RunTool(_sevenZip, work, "x", "-y", "-o" + extract, archive);
        if (xExit != 0) throw new Exception($"7-Zip extract failed: {xOutput}");
        var inspection = await new ArchiveInspector().InspectAsync(set, false, extract,
            null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Extracted, inspection.Status, "7z inspection status");
    }

    private static async Task TestVerificationLevels()
    {
        RequireRar();
        var work = Fixture("verify-work");
        WriteFile(Path.Combine(work, "content", "one.txt"), 320, 110);
        WriteFile(Path.Combine(work, "content", "two.bin"), 4_096, 111);
        var archive = CreateRar("verify.rar", "content", work);
        var set = ArchiveSetResolver.Resolve(new[] { archive }).Single();
        var extractRoot = Path.Combine(_root, "verify-extract");
        ExtractRar(archive, extractRoot);
        var folder = extractRoot;

        var inspector = new ArchiveInspector();
        var shallow = await inspector.InspectAsync(set, deep: false, folder, null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Extracted, shallow.Status, "shallow status");
        AssertEqual(VerificationLevel.Sizes, shallow.Level, "shallow level");

        var deep = await inspector.InspectAsync(set, deep: true, folder, null, CancellationToken.None);
        AssertEqual(VerificationLevel.Checksums, deep.Level, "deep level");

        var snapshot = deep.Verification!;
        Assert(ExtractionVerifier.RecheckSnapshot(snapshot, out _), "fresh snapshot should match");
        File.AppendAllText(Path.Combine(folder, "content", "one.txt"), "x");
        Assert(!ExtractionVerifier.RecheckSnapshot(snapshot, out var changed), "modified file not detected");
        AssertEqual(1, changed, "changed file count");

        File.WriteAllText(Path.Combine(folder, "content", "extra.txt"), "extra");
        var extras = await ExtractionVerifier.AnalyzeExtrasAsync(folder, snapshot, CancellationToken.None);
        Assert(extras.ExtraFiles >= 1, "extra file was not detected");
    }

    private static async Task TestRemovalGuards()
    {
        RequireRar();
        var work = Fixture("guard-work");
        WriteFile(Path.Combine(work, "src", "file.txt"), 512, 120);
        var archive = CreateRar("guard.rar", "src", work);
        Directory.Delete(Path.Combine(work, "src"), recursive: true);
        var set = ArchiveSetResolver.Resolve(new[] { archive }).Single();

        var service = new ArchiveRemovalService();
        var noExtract = await service.RemoveAsync(set, null, true, true, false, null, CancellationToken.None);
        Assert(!noExtract.Removed, "archive removed without an extracted copy");
        AssertEqual(ExtractionStatus.NotExtracted.ToString(), noExtract.BlockReason, "missing extraction block reason");

        var folder = Path.Combine(_root, "guard-extract");
        ExtractRar(archive, folder);
        var inspection = await new ArchiveInspector().InspectAsync(set, true, folder,
            null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Extracted, inspection.Status, "guard fixture extraction");
        await Task.Delay(3_200);

        using (var locked = new FileStream(archive, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var blocked = await service.RemoveAsync(set, inspection.ExtractedFolder, true, true, false, null, CancellationToken.None);
            Assert(!blocked.Removed, "archive removed while it was locked");
        }

        var removed = await service.RemoveAsync(set, inspection.ExtractedFolder, true, true, false, null, CancellationToken.None);
        Assert(removed.Removed, "verified archive was not removed: " + removed.Message);
        Assert(!File.Exists(archive), "archive still exists after removal");
        Assert(removed.RecoveredBytes > 0, "recovered bytes not reported");

        var folderRemoval = await ExtractedCopyRemover.RemoveAsync(inspection, false, CancellationToken.None);
        Assert(folderRemoval.Removed, "extracted folder was not removed: " + folderRemoval.Message);
        Assert(!Directory.Exists(inspection.ExtractedFolder!), "extracted folder still exists");
    }

    private static AppSettings RecoverySettings(string folder, RecoveryMode mode, bool enabled = true) => new()
    {
        RecoveryEnabled = enabled,
        RecoveryMode = mode.ToString(),
        MonitoredFolders = new List<string> { folder },
        MonitoredExtensions = new List<string> { ".rar", ".zip" },
        NotificationsEnabled = false,
        UseRecycleBin = false,
        AllowSizeOnlyAutoDelete = false,
        OnlyObservedExtractions = false,
        SettleSeconds = 3,
        MinArchiveSizeMb = 0
    };

    private static ArchiveSet PrepareRecoveryArchive(string folderName, string archiveName, string contentName, int seed)
    {
        RequireRar();
        var folder = Fixture(folderName);
        var work = Fixture(folderName + "-src");
        WriteFile(Path.Combine(work, contentName, "document.txt"), 640, seed);
        WriteFile(Path.Combine(work, contentName, "data.bin"), 3_500, seed + 1);
        var archive = CreateRar(archiveName, contentName, work);
        ExtractRar(archive, folder);
        return ArchiveSetResolver.Resolve(new[] { archive }).Single();
    }

    private static async Task TestRecoverySwitch()
    {
        var folder = Fixture("rec-off");
        using var db = new IndexDatabase(Path.Combine(folder, "index.db"));
        var settings = RecoverySettings(folder, RecoveryMode.Automatic, enabled: false);
        await using var service = new RecoveryService(db, () => settings);
        service.Start();
        Assert(!service.IsRunning, "recovery started while the master switch was off");
        AssertEqual("Off", service.Status, "status while off");
    }

    private static async Task TestRecoveryAutomatic()
    {
        var set = PrepareRecoveryArchive("rec-auto", "auto.rar", "payload", 130);
        var folder = Path.GetDirectoryName(set.FirstVolumePath)!;
        using var db = new IndexDatabase(Path.Combine(_root, "rec-auto-index.db"));
        var settings = RecoverySettings(folder, RecoveryMode.Automatic);
        await using var service = new RecoveryService(db, () => settings);
        service.Start();
        try
        {
            var record = await WaitForRecord(db, r => r.StateValue == RecoveryState.Removed, 75_000);
            if (record is null)
            {
                var diagnostic = string.Join(" ; ", db.GetRecoveryRecords(50)
                    .Select(r => $"{r.StateValue} [{r.Verification}] {r.Message}"));
                throw new Exception("automatic recovery never reached the Removed state. " + diagnostic);
            }
            Assert(!File.Exists(set.FirstVolumePath), "automatic mode left the archive on disk");
            Assert(record!.RecoveredBytes > 0, "automatic mode did not record recovered bytes");
            Assert(record.UndoAvailable == false, "permanent delete must not advertise undo");
        }
        finally
        {
            await service.StopAsync();
        }
    }

    private static async Task TestRecoveryConfirmation()
    {
        var set = PrepareRecoveryArchive("rec-confirm", "confirm.rar", "bundle", 140);
        var folder = Path.GetDirectoryName(set.FirstVolumePath)!;
        using var db = new IndexDatabase(Path.Combine(_root, "rec-confirm-index.db"));
        var settings = RecoverySettings(folder, RecoveryMode.Confirmation);
        await using var service = new RecoveryService(db, () => settings);
        service.Start();
        try
        {
            var record = await WaitForRecord(db, r => r.StateValue == RecoveryState.AwaitingConfirmation, 75_000);
            Assert(record is not null, "confirmation mode never asked for approval");
            Assert(File.Exists(set.FirstVolumePath), "confirmation mode deleted the archive without approval");

            var outcome = await service.ApproveAsync(record!.Id, CancellationToken.None);
            Assert(outcome.Removed, "approval did not remove the archive: " + outcome.Message);
            Assert(!File.Exists(set.FirstVolumePath), "archive still present after approval");
            var after = db.GetRecoveryRecords().First(r => r.Id == record.Id);
            AssertEqual(RecoveryState.Removed, after.StateValue, "record state after approval");
        }
        finally
        {
            await service.StopAsync();
        }
    }

    private static async Task TestRecoveryDeny()
    {
        var set = PrepareRecoveryArchive("rec-deny", "deny.rar", "kept", 150);
        var folder = Path.GetDirectoryName(set.FirstVolumePath)!;
        using var db = new IndexDatabase(Path.Combine(_root, "rec-deny-index.db"));
        var settings = RecoverySettings(folder, RecoveryMode.Confirmation);
        await using var service = new RecoveryService(db, () => settings);
        service.Start();
        try
        {
            var record = await WaitForRecord(db, r => r.StateValue == RecoveryState.AwaitingConfirmation, 75_000);
            Assert(record is not null, "deny test never reached approval");
            await service.DenyAsync(record!.Id);
            await Task.Delay(500);
            var after = db.GetRecoveryRecords().First(r => r.Id == record.Id);
            AssertEqual(RecoveryState.Ignored, after.StateValue, "record state after denial");
            Assert(File.Exists(set.FirstVolumePath), "denied archive was deleted");
        }
        finally
        {
            await service.StopAsync();
        }
    }

    private static async Task<RecoveryRecord?> WaitForRecord(
        IndexDatabase db,
        Func<RecoveryRecord, bool> predicate,
        int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            var match = db.GetRecoveryRecords(200).FirstOrDefault(predicate);
            if (match is not null) return match;
            await Task.Delay(400);
        }
        return null;
    }

    private static async Task TestExtractedCopyRemoval()
    {
        RequireRar();
        var work = Fixture("copy-work");
        WriteFile(Path.Combine(work, "bundle", "file.bin"), 2_048, 160);
        var archive = CreateRar("copy.rar", "bundle", work);
        var set = ArchiveSetResolver.Resolve(new[] { archive }).Single();
        var folder = Path.Combine(_root, "copy-extract");
        ExtractRar(archive, folder);
        var inspection = await new ArchiveInspector().InspectAsync(set, true, folder,
            null, CancellationToken.None);
        AssertEqual(ExtractionStatus.Extracted, inspection.Status, "copy fixture extraction");
        var removal = await ExtractedCopyRemover.RemoveAsync(inspection, false, CancellationToken.None);
        Assert(removal.Removed, "extracted copy removal failed: " + removal.Message);
        Assert(!Directory.Exists(inspection.ExtractedFolder!), "extracted copy still exists");
    }
}
