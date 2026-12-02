using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// Which server a root uses, as the record says once it leaves its own (MoveMarker). A root runs its own Message Link Server from its first launch
/// (ProtocolMode.Settle); the one way off it is joining a server elsewhere from a new copy (MainWindow.Server).
/// </summary>
internal static class OwnServerSwitch
{
    /// <summary>
    /// A new copy, with nothing signed in, joined a server elsewhere (MainWindow.Server): it is that server's client from its next launch. The only choices it
    /// holds are the ones it was installed with, so nothing is carried there.
    /// </summary>
    public static void LeaveFor(string dataRoot, string serverId, DateTimeOffset now) =>
        MoveMarker.Write(dataRoot, new MoveMark(MoveState.Moved, JoinedId + ProtocolClient.NewOperationId(), serverId, At: now.ToUnixTimeMilliseconds()));

    private const string JoinedId = "joined-";

    /// <summary>The record says this PC joined its server with nothing of its own (<see cref="LeaveFor"/>).</summary>
    public static bool Joined(MoveMark mark) => mark.State == MoveState.Moved && mark.Id?.StartsWith(JoinedId, StringComparison.Ordinal) == true;
}
