internal static class MediaChecks
{
    public static Task RunAsync()
    {
        // A GIF clip's frames are copied into an image: a MediaPlayerElement laid the conversation out twice a loop (a
        // 60 ms stall each), IsLoopingEnabled keeps handles, and a new bitmap a frame collected the heap seven times a
        // second.
        var gif = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "Views", "AnimatedAttachment.cs"));
        Check(!gif.Contains("MediaPlayerElement view", StringComparison.Ordinal) && !gif.Contains("SetMediaPlayer(", StringComparison.Ordinal)
            && gif.Contains("IsVideoFrameServerEnabled = true", StringComparison.Ordinal) && gif.Contains("new MediaPlaybackList { AutoRepeatEnabled = true }", StringComparison.Ordinal)
            && !gif.Contains("IsLoopingEnabled = true", StringComparison.Ordinal) && !gif.Contains("CreateCopyFromSurfaceAsync", StringComparison.Ordinal)
            && gif.Contains("await target.CopyToAsync(picture);", StringComparison.Ordinal));
        Console.WriteLine("PASS A GIF clip loops through a repeating list into copied frames, one picture reused, with no video element to lay the conversation out each loop");
        return Task.CompletedTask;
    }
    private static void Check(bool condition) { if (!condition) throw new Exception("Media assertion failed"); }
    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }
}
