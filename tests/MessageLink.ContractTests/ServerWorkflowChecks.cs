using System.Text.RegularExpressions;
using System.Xml.Linq;

// The GitHub workflows, read as files: nothing here runs a workflow, Docker or node, or reaches GitHub.
internal static class ServerWorkflowChecks
{
    public static void Run()
    {
        ImageFilterCoversEveryInput();
        UpstreamWatchSeesDependencies();
        StableMovesOnlyByPromotion();
        BuildKitIsPinned();
    }

    // Every BuildKit builder, the workflows' setup-buildx steps and package-linux.sh's own, runs one BuildKit release
    // named by tag and digest: buildx's default, moby/buildkit:buildx-stable-1, moves with every release.
    private static void BuildKitIsPinned()
    {
        var root = RepositoryRoot();
        const string Pinned = @"moby/buildkit:v\d+\.\d+\.\d+@sha256:[0-9a-f]{64}";
        var images = new List<string>();
        var builders = 0;
        foreach (var file in Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml"))
        {
            var lines = File.ReadAllText(file).ReplaceLineEndings("\n").Split('\n');
            for (var at = 0; at < lines.Length; at++)
            {
                if (!lines[at].Contains("docker/setup-buildx-action@", StringComparison.Ordinal)) continue;
                builders++;
                // The step starts at its "- " and runs while lines are indented past it.
                var start = at;
                while (start > 0 && !lines[start].TrimStart().StartsWith("- ", StringComparison.Ordinal)) start--;
                var indent = lines[start].IndexOf("- ", StringComparison.Ordinal);
                var end = at + 1;
                while (end < lines.Length && (lines[end].Trim().Length == 0 || lines[end].Length - lines[end].TrimStart().Length > indent)) end++;
                var image = Regex.Match(string.Join('\n', lines[start..end]), @"^\s*driver-opts:\s*image=(" + Pinned + @")\s*$", RegexOptions.Multiline);
                Check(image.Success, Path.GetFileName(file) + ":" + (at + 1) + " sets up buildx without a BuildKit image pinned by tag and digest");
                images.Add(image.Groups[1].Value);
            }
        }
        var package = File.ReadAllText(Path.Combine(root, "docker", "messages-server", "release", "package-linux.sh")).ReplaceLineEndings("\n")
            .Replace("\\\n", " ", StringComparison.Ordinal);
        foreach (var line in package.Split('\n').Where(line => Regex.IsMatch(line, @"\bdocker buildx create\b")))
        {
            builders++;
            var image = Regex.Match(line, @"--driver-opt image=(" + Pinned + @")(\s|$)");
            Check(image.Success, "package-linux.sh creates a builder without a BuildKit image pinned by tag and digest");
            images.Add(image.Groups[1].Value);
        }
        Check(builders >= 3 && images.Distinct(StringComparer.Ordinal).Count() == 1, "the builders don't all run the same pinned BuildKit");
        Console.WriteLine("PASS Every BuildKit builder, in the workflows and package-linux.sh, runs the same BuildKit release pinned by tag and digest");
    }

    // One channel: a build pushes nightly and its exact tag, and its stable job then calls the promote workflow on that
    // exact tag, which moves latest (the image's one moving tag, which the Community Applications template and
    // install-unraid.sh follow) and publishes the Linux package; run by hand, the same workflow rolls stable back. Its
    // refusals are tested by check_install.py's PromoteChecks (on GitHub, before every move); this reads both workflows
    // for what keeps them in their lanes. The Linux package and its release are tested by LinuxPackageChecks.
    private static void StableMovesOnlyByPromotion()
    {
        var root = RepositoryRoot();
        var image = File.ReadAllText(Path.Combine(root, ".github", "workflows", "messages-server.yml")).ReplaceLineEndings("\n");
        var tags = image.Split('\n').Where(line => line.Contains("output.write('tags<<TAGS", StringComparison.Ordinal)).ToArray();
        Check(tags.Length == 1 && tags[0].Contains("output.write('tags<<TAGS\\n' + image + ':' + exact + '\\nTAGS\\n')", StringComparison.Ordinal),
            "a build publishes more than its exact tag");
        Check(image.Contains("tags: ${{ steps.metadata.outputs.tags }}", StringComparison.Ordinal), "the image is pushed under tags other than the metadata step's");
        Check(image.Contains("PROTECTED = {'latest'}", StringComparison.Ordinal)
            && image.Contains("or PROTECTED & set(tags(version))]", StringComparison.Ordinal), "the cleanup could remove the image latest names");
        // Stable follows the build only through the promote workflow's checks, on the build's own exact tag, after the
        // image is published.
        var stableAt = image.IndexOf("\n  stable:\n", StringComparison.Ordinal);
        var stable = stableAt < 0 ? "" : image[stableAt..];
        Check(stable.Contains("\n    needs: [image]\n", StringComparison.Ordinal)
            && stable.Contains("\n    uses: ./.github/workflows/messages-server-promote.yml\n", StringComparison.Ordinal)
            && stable.Contains("\n      image: ${{ needs.image.outputs.exact }}\n      from_build: true\n", StringComparison.Ordinal)
            && image.Contains("\n    outputs:\n      exact: ${{ steps.metadata.outputs.exact }}\n", StringComparison.Ordinal)
            && image.Contains("\nconcurrency:\n  group: messages-server-ghcr\n  cancel-in-progress: false\n", StringComparison.Ordinal),
            "a build's image is not made stable through the promote workflow on its exact tag, after the image, inside the build's group");

        var promote = File.ReadAllText(Path.Combine(root, ".github", "workflows", "messages-server-promote.yml")).ReplaceLineEndings("\n");
        var trigger = promote[promote.IndexOf("\non:\n", StringComparison.Ordinal)..promote.IndexOf("\npermissions:", StringComparison.Ordinal)];
        Check(trigger.Contains("  workflow_dispatch:", StringComparison.Ordinal) && trigger.Contains("  workflow_call:", StringComparison.Ordinal)
            && !Regex.IsMatch(trigger, @"^  (push|pull_request\w*|schedule|workflow_run|repository_dispatch):", RegexOptions.Multiline),
            "the promote workflow runs on something other than a build's call or the owner's dispatch");
        // Only the public repository's main publishes: a fork or the private archive builds and promotes nothing.
        const string Publishes = "    if: github.ref == 'refs/heads/main' && github.repository == 'wrenchware/message-link'\n";
        Check(promote.Contains(Publishes, StringComparison.Ordinal), "the promote workflow runs from a branch other than main or another repository");
        Check(Regex.Matches(image, Regex.Escape(Publishes)).Count == 2 && !image.Contains("\n  source:\n", StringComparison.Ordinal),
            "the image workflow's image and stable jobs run from a branch other than main or another repository");
        // Publishing uses each job's own token: no long-lived registry token, which a workflow on any branch could
        // read, is named anywhere.
        foreach (var file in Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml"))
            Check(!File.ReadAllText(file).Contains("MESSAGES_GHCR_TOKEN", StringComparison.Ordinal), Path.GetFileName(file) + " still names the classic registry token");
        var imageJob = image[image.IndexOf("\n  image:\n", StringComparison.Ordinal)..stableAt];
        Check(imageJob.Contains("\n    permissions:\n      contents: read\n      packages: write\n      id-token: write\n", StringComparison.Ordinal)
            && imageJob.Contains("password: ${{ secrets.GITHUB_TOKEN }}", StringComparison.Ordinal)
            && imageJob.IndexOf("cosign sign --yes \"$IMAGE@$DIGEST\"", StringComparison.Ordinal) > imageJob.IndexOf("docker/build-push-action", StringComparison.Ordinal)
            && imageJob.Contains("DIGEST: ${{ steps.build.outputs.digest }}", StringComparison.Ordinal),
            "the image job does not push with its own token and sign the pushed digest keylessly");
        // A dry run moves nothing and keeps out of the group: GitHub cancels a waiting run when another joins its
        // group, so one could cancel a waiting build. Called from a build, it takes a group of its own: the build holds
        // the image workflow's group already, and a called workflow in it deadlocks.
        const string Group = "concurrency:\n  group: ${{ inputs.dry_run && format('messages-server-promote-dry-run-{0}', github.run_id) || inputs.from_build && "
            + "format('messages-server-stable-{0}', github.run_id) || 'messages-server-ghcr' }}\n  cancel-in-progress: false\n";
        Check(promote.Contains(Group, StringComparison.Ordinal), "a rollback can run beside a build and its cleanup, a dry run joins their group, or a build's call deadlocks");
        // The image reaches only the checking script's environment: a ${{ }} in a run block is a shell injection. The
        // dry-run switch is read only by the group and the steps' if: lines, and from_build only by the group.
        var imageInput = Regex.Matches(promote, @"inputs\.image\b").Count;
        Check(imageInput == 1 && promote.Contains("          INPUT_IMAGE: ${{ inputs.image }}\n", StringComparison.Ordinal) && !promote.Contains("github.event.inputs", StringComparison.Ordinal),
            "the promote workflow uses its image input outside the checking script's environment");
        var other = promote.Split('\n').Where(line => line.Contains("inputs.", StringComparison.Ordinal) && !line.Contains("INPUT_IMAGE: ${{ inputs.image }}", StringComparison.Ordinal)).ToArray();
        Check(other.Length > 0 && other.All(line => Regex.IsMatch(line, @"^\s*(- )?(if|group): \$\{\{ [^}]*inputs\.dry_run\b")
                && !Regex.IsMatch(line, @"inputs\.(?!dry_run\b|from_build\b)") && (!line.Contains("inputs.from_build", StringComparison.Ordinal) || line.TrimStart().StartsWith("group:", StringComparison.Ordinal))),
            "the promote workflow reads its dry-run or from_build input somewhere other than the group and the steps' conditions");
        int At(string text) => promote.IndexOf(text, StringComparison.Ordinal);
        var tests = At("check_install.py PromoteChecks");
        var check = At("promote-server-image.py check");
        // latest names only what main's image workflow signed at the build's commit.
        var signed = At("cosign verify \"$IMAGE@$DIGEST\"");
        Check(signed > check && promote.Contains("--certificate-identity \"https://github.com/$GITHUB_REPOSITORY/.github/workflows/messages-server.yml@refs/heads/main\"", StringComparison.Ordinal)
            && promote.Contains("--certificate-github-workflow-sha \"$COMMIT\"", StringComparison.Ordinal),
            "the promote workflow does not check, before anything moves, that main's image workflow signed the build at its commit");
        var token = At("publish-linux.sh check");
        var package = At("package-linux.sh --image");
        var create = At("docker buildx imagetools create \"${args[@]}\" \"$IMAGE@$DIGEST\"");
        var verify = At("promote-server-image.py verify");
        var publish = At("publish-linux.sh publish");
        Check(tests > 0 && check > tests && token > signed && package > token && create > package && verify > create && publish > verify,
            "the promote workflow does not test, check, check the release token, build the Linux package, re-tag by digest, verify and publish, in that order");
        Check(!promote.Contains("build-push-action", StringComparison.Ordinal) && !promote.Contains("--annotation", StringComparison.Ordinal), "a promotion rebuilds or changes the image");

        // The repository's Actions settings allow GitHub's own actions, the three Docker ones below and the Scorecard
        // action, each pinned to a commit; any other action (sigstore/cosign-installer among them) makes the whole run a startup failure.
        // Widening that list is the repository owner's decision, made in its settings, not in a workflow.
        foreach (var file in Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml"))
            foreach (Match used in Regex.Matches(File.ReadAllText(file), @"^\s*(?:- )?uses:\s*(\S+)", RegexOptions.Multiline))
            {
                var action = used.Groups[1].Value;
                Check(action.StartsWith("./", StringComparison.Ordinal)
                    || (Regex.IsMatch(action, @"^(actions|github)/[\w.-]+(/[\w./-]+)?@[0-9a-f]{40}$")
                        || Regex.IsMatch(action, @"^(docker/(build-push-action|login-action|setup-buildx-action)|ossf/scorecard-action)@[0-9a-f]{40}$")),
                    Path.GetFileName(file) + " uses " + action + ", which the repository's Actions settings don't allow, or not pinned to a commit");
            }

        // No other workflow touches the package's tags.
        foreach (var file in Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml"))
        {
            var name = Path.GetFileName(file);
            if (name is "messages-server.yml" or "messages-server-promote.yml") continue;
            var text = File.ReadAllText(file);
            Check(!text.Contains("messages-server:", StringComparison.Ordinal) && !text.Contains("imagetools", StringComparison.Ordinal), name + " publishes or re-tags the server image");
        }
        Console.WriteLine("PASS A build pushes with its own job's token and signs the pushed digest keylessly; no workflow names the classic registry token; a promotion moves latest only to an image main's image workflow signed at its commit. A build pushes its exact tag alone, then makes that image latest through the promote workflow inside its own run's group, once the image is published; stable tags move only by that workflow from main (a build's call or a rollback by hand), by digest, after the release token and the Linux package are checked and before that package is published; a dry run moves nothing and stays out of the image workflow's group; a build publishes only its exact tag; the cleanup keeps what latest names");
    }

    // The image workflow runs only for pushes its paths filter names. A file compiled into the Linux server from
    // outside the folders the filter lists (RunMarker.cs from the app, ServerPorts.cs from the Windows server, the
    // Google helper transport from its spike) would change the image without building it. Every project in the server's
    // graph, and every file one of them compiles or embeds from elsewhere, must match the filter.
    private static void ImageFilterCoversEveryInput()
    {
        var root = RepositoryRoot();
        var filters = PushPaths(File.ReadAllText(Path.Combine(root, ".github", "workflows", "messages-server.yml")).ReplaceLineEndings("\n"));
        Check(filters.Count > 0, "the image workflow has no push paths filter");
        var patterns = filters.Select(Glob).ToArray();
        bool Covered(string relative) => patterns.Any(pattern => pattern.IsMatch(relative));

        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>([Path.Combine(root, "src", "MessageLink.Server.Linux", "MessageLink.Server.Linux.csproj")]);
        var inputs = 0;
        while (queue.TryDequeue(out var project))
        {
            project = Path.GetFullPath(project);
            if (!seen.Add(project)) continue;
            var folder = Path.GetDirectoryName(project)!;
            if (!Covered(Relative(root, Path.Combine(folder, "Any.cs")))) missing.Add(Relative(root, folder) + "/");
            foreach (var item in XDocument.Load(project).Descendants())
            {
                var include = item.Attribute("Include")?.Value;
                if (string.IsNullOrEmpty(include) || include.Contains("$(", StringComparison.Ordinal)) continue;
                var target = Path.GetFullPath(Path.Combine(folder, include.Replace('\\', '/')));
                switch (item.Name.LocalName)
                {
                    case "ProjectReference":
                        queue.Enqueue(target);
                        break;
                    case "Compile" or "EmbeddedResource":
                        inputs++;
                        if (!Covered(Relative(root, target))) missing.Add(Relative(root, target));
                        break;
                }
            }
        }
        Check(seen.Count >= 8 && inputs >= 3, $"the Linux server's project graph was not read: {seen.Count} projects, {inputs} linked inputs");
        Check(missing.Count == 0, "the image workflow's paths filter misses what the Linux server is built from: " + string.Join(", ", missing));
        // The matcher itself: one that matched everything would pass the check above whatever the filter said.
        Check(!Covered("README.md") && !Covered("tools/Release.ps1") && !Covered("helpers/Instagram/README.md"),
            "the paths matcher is wrong, or the filter takes in what the image is not built from");
        Console.WriteLine($"PASS The image workflow's paths filter covers all {seen.Count} projects of the Linux server and the {inputs} files they compile from elsewhere");
    }

    // The upstream watch counts a commit relevant when it touches the code the helpers use OR the upstream module's
    // go.mod/go.sum: otherwise a dependency-only bump (whatsmeow, req) is missed and can close an open issue. The
    // behaviour is tested by upstream-watch.test.js against a stand-in for GitHub; this, without node, makes sure the
    // script watches those files and that the workflow runs the test before the watch.
    private static void UpstreamWatchSeesDependencies()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, ".github", "scripts", "upstream-watch.js")).ReplaceLineEndings("\n");
        Check(Regex.IsMatch(script, @"const DEPENDENCIES = \['go\.mod', 'go\.sum'\];"), "the upstream watch does not name go.mod and go.sum");
        Check(Regex.IsMatch(script, @"function watchedPaths\(w\) \{\n  return \[\.\.\.w\.paths, \.\.\.DEPENDENCIES\];"), "the upstream watch's paths leave out the dependencies");
        Check(Regex.IsMatch(script, @"const watched = watchedPaths\(w\);\n(?:.*\n){0,2}  for \(const path of watched\) \{"), "the upstream watch's commit search leaves out the dependencies");
        Check(script.Contains("moduleChanges(cmp.files)", StringComparison.Ordinal), "the upstream issue no longer notes the changed module lines");
        Check(File.Exists(Path.Combine(root, ".github", "scripts", "upstream-watch.test.js")), "the upstream watch's offline test is missing");
        var workflow = File.ReadAllText(Path.Combine(root, ".github", "workflows", "upstream-watch.yml")).ReplaceLineEndings("\n");
        var test = workflow.IndexOf("run: node .github/scripts/upstream-watch.test.js", StringComparison.Ordinal);
        Check(test > 0 && test < workflow.IndexOf("require(require('path').resolve('.github/scripts/upstream-watch.js'))", StringComparison.Ordinal),
            "the upstream watch workflow does not run its offline test before the watch");
        Console.WriteLine("PASS The upstream watch counts upstream go.mod/go.sum changes and its workflow runs the offline test first");
    }

    // The `paths:` list under `on: push:`, comments skipped.
    private static List<string> PushPaths(string workflow)
    {
        var lines = workflow.Split('\n');
        var push = Array.FindIndex(lines, line => line == "  push:");
        var start = Array.FindIndex(lines, push + 1, line => line == "    paths:");
        Check(push >= 0 && start > push, "the image workflow's push paths were not found");
        var paths = new List<string>();
        for (var i = start + 1; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('#')) continue;
            if (!line.StartsWith("- ", StringComparison.Ordinal)) break;
            paths.Add(line[2..].Trim().Trim('\'', '"'));
        }
        return paths;
    }

    // GitHub's filter patterns: ** crosses folders, * and ? do not.
    private static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace(@"\*\*", "\0").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]").Replace("\0", ".*") + "$");

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"at ServerWorkflowChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
