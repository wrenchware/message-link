using System.Diagnostics;

// Code and comments say why, never which tool wrote or reviewed them: .github/scripts/word-check.py owns the rule and
// its words, and CI runs it on every push and pull request. Run here too, so a harness run fails before the push. It
// needs the Python under .local\toolchains\python; without it the check is a SKIP, which MESSAGELINK_REQUIRE_PYTHON=1
// (the release path) turns into a failure.
internal static class ProvenanceChecks
{
    public static void Run()
    {
        var root = TestKit.AppSourceRoot();
        var python = HermesReportScriptChecks.FindPython(root);
        if (python is null)
        {
            if (Environment.GetEnvironmentVariable("MESSAGELINK_REQUIRE_PYTHON") == "1")
                throw new Exception(@"Python is required (MESSAGELINK_REQUIRE_PYTHON=1) and none is under .local\toolchains\python");
            Console.WriteLine(@"SKIP The word check (no Python under .local\toolchains\python; CI runs it)");
            return;
        }
        var script = Path.Combine(root, ".github", "scripts", "word-check.py");
        var (code, output) = Python(python, root, script, "--self-test");
        if (code != 0) throw new Exception("The word check's self-test failed:\n" + output);
        (code, output) = Python(python, root, script);
        if (code != 0) throw new Exception(output);
        Console.WriteLine("PASS " + output.Trim().Split('\n')[^1].Trim());
    }

    private static (int Code, string Output) Python(string python, string root, params string[] arguments)
    {
        var start = new ProcessStartInfo(python) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output.Result + error);
    }
}
