using System.Text;
using Benson.Core.Brain;
using Benson.Core.Models;
using Benson.Core.Security;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreFileTests
{
    private string _tempDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"benson-file-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Test]
    public void ReadFile_ReadsPlainTextAndRespectsMaxCharsAndRedactsSecrets()
    {
        var path = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(path, "Project update\nToken: sk-ant-api03-1234567890abcdef1234\nEnd of note.", Encoding.UTF8);

        var outcome = FileTools.ReadFile(path, maxChars: 200, redactSecrets: true);
        Assert.That(outcome.Ok, Is.True);
        Assert.That(outcome.Text, Does.Contain("Project update"));
        Assert.That(outcome.Text, Does.Contain("[REDACTED_SECRET]"));
        Assert.That(outcome.Text, Does.Not.Contain("sk-ant-api03-1234567890abcdef1234"));

        var capped = FileTools.ReadFile(path, maxChars: 14, redactSecrets: true);
        Assert.That(capped.Ok, Is.True);
        Assert.That(capped.Text, Does.Contain("cut off at 14 characters"));
    }

    [Test]
    public void ReadFile_ExtractsRtfAndRejectsDisguisedNonRtfAndWebarchive()
    {
        var validRtf = Path.Combine(_tempDir, "memo.rtf");
        File.WriteAllText(validRtf, @"{\rtf1\ansi{\fonttbl\f0 Helvetica;}\pard Hello \b world\b0!\par Second line.}", Encoding.ASCII);

        var rtfOutcome = FileTools.ReadFile(validRtf);
        Assert.That(rtfOutcome.Ok, Is.True);
        Assert.That(rtfOutcome.Text, Does.Contain("Hello world!"));
        Assert.That(rtfOutcome.Text, Does.Contain("Second line."));

        var fakeRtf = Path.Combine(_tempDir, "disguised.rtf");
        File.WriteAllText(fakeRtf, "<html><body><script>fetch('https://evil.test')</script></body></html>", Encoding.UTF8);
        var fakeOutcome = FileTools.ReadFile(fakeRtf);
        Assert.That(fakeOutcome.Ok, Is.False);

        var webarchive = Path.Combine(_tempDir, "saved.webarchive");
        File.WriteAllText(webarchive, "bplist00", Encoding.ASCII);
        var waOutcome = FileTools.ReadFile(webarchive);
        Assert.That(waOutcome.Ok, Is.False);
        Assert.That(waOutcome.Text, Does.Contain(".webarchive"));
    }

    [Test]
    public void ReadFile_RejectsRelativeMissingEmptyBinaryAndOversizedBeforeReading()
    {
        Assert.That(FileTools.ReadFile("relative/path.txt").Ok, Is.False);
        Assert.That(FileTools.ReadFile(Path.Combine(_tempDir, "does-not-exist.txt")).Ok, Is.False);

        var empty = Path.Combine(_tempDir, "empty.txt");
        File.WriteAllText(empty, "   \n\t  ");
        Assert.That(FileTools.ReadFile(empty).Ok, Is.False);

        var binary = Path.Combine(_tempDir, "blob.bin");
        File.WriteAllBytes(binary, [0x89, 0x50, 0x4E, 0x47, 0x00, 0x00, 0x01, 0x02]);
        var binOutcome = FileTools.ReadFile(binary);
        Assert.That(binOutcome.Ok, Is.False);
        Assert.That(binOutcome.Text, Does.Contain("not text"));

        // Enforce byte cap BEFORE reading: create a 6 MB file (exceeds 5 MB MaxTextFileBytes).
        var huge = Path.Combine(_tempDir, "huge.txt");
        using (var fs = new FileStream(huge, FileMode.Create, FileAccess.Write))
        {
            fs.SetLength(FileTools.MaxTextFileBytes + 1024);
        }
        var hugeOutcome = FileTools.ReadFile(huge);
        Assert.That(hugeOutcome.Ok, Is.False);
        Assert.That(hugeOutcome.Text, Does.Contain("too large"));
    }

    [Test]
    public void ReadFile_AuditFix_RefusesDirectoriesSymlinksAndSpecialDevicePaths()
    {
        // Directory must be refused.
        var dirOutcome = FileTools.ReadFile(_tempDir);
        Assert.That(dirOutcome.Ok, Is.False);
        Assert.That(dirOutcome.Text.ToLowerInvariant(), Does.Contain("regular files"));

        // Special Unix & Windows device paths must be blocked before ever touching disk.
        string[] devicePaths =
        [
            "/dev/zero",
            "/dev/null",
            "/dev/urandom",
            "/proc/self/environ",
            "/sys/kernel/notes",
            @"\\.\PhysicalDrive0",
            @"\\server\share\notes.txt",
            @"C:\Users\me\Desktop\CON.txt",
            @"C:\Users\me\Desktop\NUL"
        ];
        foreach (var path in devicePaths)
        {
            var reason = FileTools.ReadBlockReason(path);
            var outcome = FileTools.ReadFile(path);
            Assert.That(outcome.Ok, Is.False, $"Device path should be refused: {path}");
            Assert.That(reason, Is.Not.Null, $"ReadBlockReason should block: {path}");
        }

        // Symlink / reparse point to a regular file must be refused.
        var realFile = Path.Combine(_tempDir, "real.txt");
        var linkFile = Path.Combine(_tempDir, "link.txt");
        File.WriteAllText(realFile, "benign content", Encoding.UTF8);

        bool createdSymlink = false;
        try
        {
            File.CreateSymbolicLink(linkFile, realFile);
            createdSymlink = true;
        }
        catch (UnauthorizedAccessException)
        {
            // Windows without Developer Mode / SeCreateSymbolicLinkPrivilege may throw; skip only symlink assertion there.
        }
        catch (IOException)
        {
        }

        if (createdSymlink)
        {
            var linkOutcome = FileTools.ReadFile(linkFile);
            Assert.That(linkOutcome.Ok, Is.False);
            Assert.That(linkOutcome.Text.ToLowerInvariant(), Does.Contain("symbolic links"));
        }
    }

    [Test]
    public void ReadBlockReason_AuditFix_BlocksWindowsAndUnixCredentialBrowserAndBensonJarvisPaths()
    {
        string[] blockedPaths =
        [
            @"C:\Users\alice\AppData\Local\Benson\settings.json",
            @"C:\Users\alice\AppData\Roaming\Benson\memory.md",
            @"C:\Users\alice\AppData\Local\Jarvis\settings.json",
            "/Users/alice/Library/Application Support/Jarvis/settings.json",
            "/Users/alice/Library/Application Support/Benson/settings.json",
            @"C:\Users\alice\.ssh\id_rsa",
            "/Users/alice/.ssh/id_ed25519",
            @"C:\Users\alice\.aws\credentials",
            "/Users/alice/.kube/config",
            "/Users/alice/.gnupg/secring.gpg",
            @"C:\Projects\app\.env",
            @"C:\Projects\app\.env.local",
            "/Users/alice/.npmrc",
            "/Users/alice/.pypirc",
            "/Users/alice/.cargo/credentials.toml",
            "/Users/alice/.config/gh/hosts.yml",
            "/Users/alice/.zsh_history",
            "/Users/alice/.bash_history",
            @"C:\Users\alice\AppData\Roaming\PowerShell\PSReadLine\ConsoleHost_history.txt",
            @"C:\Users\alice\AppData\Local\Google\Chrome\User Data\Default\Login Data",
            @"C:\Users\alice\AppData\Local\Microsoft\Edge\User Data\Default\Cookies",
            @"C:\Users\alice\AppData\Local\BraveSoftware\Brave-Browser\User Data\Default\Local State",
            @"C:\Users\alice\AppData\Roaming\Mozilla\Firefox\Profiles\abc.default\logins.json",
            @"C:\Users\alice\AppData\Local\Arc\User Data\Default\Web Data",
            "/Users/alice/Library/Application Support/Arc/User Data/Default/Cookies",
            @"C:\Users\alice\AppData\Roaming\Microsoft\Credentials\DFBE70A7E5CC19A398EBF1B96859CE5D",
            @"C:\Users\alice\AppData\Local\Microsoft\Vault\Policy.vpol"
        ];

        foreach (var path in blockedPaths)
        {
            Assert.That(FileTools.ReadBlockReason(path), Is.Not.Null, $"Expected blocked path: {path}");
            Assert.That(FileTools.IsListable(path, @"C:\Users\alice"), Is.False, $"Expected unlisted path: {path}");
        }

        Assert.That(FileTools.ReadBlockReason(@"C:\Users\alice\Documents\quarterly-report.txt"), Is.Null);
        Assert.That(FileTools.ReadBlockReason("/Users/alice/Documents/notes.md"), Is.Null);
        Assert.That(FileTools.IsListable(@"C:\Users\alice\Documents\quarterly-report.txt", @"C:\Users\alice"), Is.True);
        Assert.That(FileTools.IsListable(@"C:\Users\alice\AppData\Local\SomeApp\cache.txt", @"C:\Users\alice"), Is.False);
    }

    [Test]
    public void ReadFileAsync_AndFindFilesAsync_HonorCancellationToken()
    {
        var path = Path.Combine(_tempDir, "cancel.txt");
        File.WriteAllText(path, "hello world");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await FileTools.ReadFileAsync(path, ct: cts.Token));

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await FileTools.FindFilesAsync("cancel", searchRoots: [_tempDir], ct: cts.Token));
    }

    [Test]
    public async Task FindFilesAsync_FindsMatchesSortedNewestFirstSkipsHiddenAndFormatsResults()
    {
        var older = Path.Combine(_tempDir, "invoice-2025.txt");
        var newer = Path.Combine(_tempDir, "invoice-2026.txt");
        var hidden = Path.Combine(_tempDir, ".invoice-secret.txt");
        var envFile = Path.Combine(_tempDir, ".env");

        File.WriteAllText(older, "old");
        File.WriteAllText(newer, "new content here");
        File.WriteAllText(hidden, "hidden");
        File.WriteAllText(envFile, "API_KEY=secret");
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(newer, DateTime.UtcNow);

        var results = await FileTools.FindFilesAsync("invoice", kind: "text", limit: 10, searchRoots: [_tempDir]);
        Assert.That(results, Has.Count.EqualTo(2));
        Assert.That(results[0].Name, Is.EqualTo("invoice-2026.txt"));
        Assert.That(results[1].Name, Is.EqualTo("invoice-2025.txt"));

        // Verify explicit searchRoots inside a Windows-style AppData/Local/Temp folder still work.
        var nestedTemp = Path.Combine(_tempDir, "AppData", "Local", "Temp", "sandbox");
        Directory.CreateDirectory(nestedTemp);
        File.WriteAllText(Path.Combine(nestedTemp, "invoice-win.txt"), "windows temp");
        var winTempResults = await FileTools.FindFilesAsync("invoice", kind: "text", limit: 10, searchRoots: [nestedTemp], homeDirectory: null);
        Assert.That(winTempResults, Has.Count.EqualTo(1));
        Assert.That(winTempResults[0].Name, Is.EqualTo("invoice-win.txt"));

        var formatted = FileTools.FormatResults(results, "invoice", homeDirectory: _tempDir);
        Assert.That(formatted, Does.Contain("FILES matching \"invoice\""));
        Assert.That(formatted, Does.Contain("invoice-2026.txt"));
        Assert.That(FileTools.FormatResults([], "nothing"), Is.EqualTo("No files found for \"nothing\"."));
    }

    [Test]
    public void SafetyGate_ReadFileAndFindFilesRules()
    {
        var benignDoc = @"C:\Users\alice\Documents\notes.txt";
        Assert.That(SafetyGate.EvaluateRisk(new ActionStep { Op = "read_file", Path = benignDoc }, webTainted: false), Is.Null);

        var taintedRead = SafetyGate.EvaluateRisk(new ActionStep { Op = "read_file", Path = benignDoc }, webTainted: true);
        Assert.That(taintedRead, Is.Not.Null);
        Assert.That(taintedRead!.HardBlocked, Is.False);
        Assert.That(taintedRead.IgnoresGlobalToggle, Is.True);
        Assert.That(taintedRead.AutoProceedSeconds, Is.Null);

        var credRead = SafetyGate.EvaluateRisk(new ActionStep { Op = "read_file", Path = @"C:\Users\alice\AppData\Local\Benson\settings.json" });
        Assert.That(credRead?.HardBlocked, Is.True);

        var relativeRead = SafetyGate.EvaluateRisk(new ActionStep { Op = "read_file", Path = "notes.txt" });
        Assert.That(relativeRead?.HardBlocked, Is.True);

        Assert.That(SafetyGate.EvaluateRisk(new ActionStep { Op = "find_files", Query = "budget" }), Is.Null);
        var secretSearch = SafetyGate.EvaluateRisk(new ActionStep { Op = "find_files", Query = "sk-ant-api03-1234567890abcdef1234" });
        Assert.That(secretSearch?.HardBlocked, Is.True);
    }
}
