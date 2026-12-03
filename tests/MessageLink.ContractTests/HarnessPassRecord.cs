using System.Diagnostics;

// A full run's pass is recorded for the pre-push hook (.githooks/pre-push) by tools\Write-HarnessPass.ps1,
// which tools\Release.ps1 -Suites also runs. A failure to record never fails the run: the push is refused instead, and
// says what to run.
static class HarnessPassRecord
{
    public static void Write(string line)
    {
        try
        {
            var repo = FindRepo();
            if (repo is null) { Console.WriteLine("PASS NOT RECORDED: no MessageLink.slnx above the harness."); return; }
            var start = new ProcessStartInfo("powershell")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = repo,
            };
            foreach (var argument in new[] { "-NoProfile", "-File", Path.Combine(repo, "tools", "Write-HarnessPass.ps1"), "-Line", line })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60))) { process.Kill(true); Console.WriteLine("PASS NOT RECORDED: Write-HarnessPass.ps1 took over 60 s."); return; }
            var text = (output.Result + error.Result).Trim();
            Console.WriteLine(process.ExitCode == 0 ? text : $"PASS NOT RECORDED (exit {process.ExitCode}): {text}");
        }
        catch (Exception ex) { Console.WriteLine($"PASS NOT RECORDED: {ex.GetType().Name}: {ex.Message}"); }
    }

    // The checkout whose build this is: bin\x64\Debug\net10.0... sits under tests\MessageLink.ContractTests.
    static string? FindRepo()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        return null;
    }
}
