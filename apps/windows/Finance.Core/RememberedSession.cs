namespace Finance.Core;

public sealed record RememberedSession(string Origin, string AccountId, string Username, string SessionId,
    string Cookie, DateTimeOffset ExpiresAt)
{
    public bool IsUsable => ExpiresAt > DateTimeOffset.UtcNow &&
        Origin is { Length: > 0 and <= 2048 } && AccountId is { Length: > 0 and <= 128 } &&
        Username is { Length: >= 3 and <= 30 } && SessionId is { Length: > 0 and <= 128 } &&
        Cookie is { Length: > 0 and <= 1024 } && Cookie.All(c => c is >= '!' and <= '~' && c is not '"' and not ',' and not ';' and not '\\');

    public override string ToString() => nameof(RememberedSession);
}
