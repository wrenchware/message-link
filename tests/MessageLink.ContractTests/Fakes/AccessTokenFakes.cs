using MessageLink.Core.Services;

// The access token store every suite that needs one uses: it answers the key it holds, which a check may change between
// reads (a profile switched, an account signed out). A store that scripts a failure or a moment stays in its suite.
internal sealed class FakeTokens(string? key) : IAccessTokenStore
{
    private volatile string? value = key;

    public string? Value { get => value; set => this.value = value; }

    public ValueTask<string?> GetAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(value);
}
