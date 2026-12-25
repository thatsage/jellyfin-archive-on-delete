namespace Jellyfin.Plugin.ArchiveOnDelete;

/// <summary>Who initiated an archive/purge operation.</summary>
public enum InitiatorKind { User, ApiKey, Anonymous }

/// <summary>Typed operation initiator: a resolved-or-resolvable user identity, or a
/// system identity (API key / anonymous). TYPED ON PURPOSE - the previous string
/// sentinels ("api-key", "unknown") shared the username namespace, so a user whose
/// name was literally "api-key" was treated as the system identity and slipped past
/// the per-child delete-permission checks of a container batch. With this type a
/// system identity can never be spelled as a username.</summary>
public readonly struct Initiator
{
    public InitiatorKind Kind { get; }

    /// <summary>User id (GUID) or username to resolve; set only when Kind == User.</summary>
    public string Value { get; }

    private Initiator(InitiatorKind kind, string value = null) { Kind = kind; Value = value; }

    /// <summary>A user identity. Null/whitespace degrades to Anonymous (never a
    /// silently unscoped operation).</summary>
    public static Initiator FromUser(string userIdOrName)
        => string.IsNullOrWhiteSpace(userIdOrName) ? Anonymous : new Initiator(InitiatorKind.User, userIdOrName);

    /// <summary>Server-level caller (API key): no user context to enforce per-child.</summary>
    public static Initiator ApiKey => new(InitiatorKind.ApiKey);

    /// <summary>Authenticated but no resolvable user identity.</summary>
    public static Initiator Anonymous => new(InitiatorKind.Anonymous);

    public bool IsUser => Kind == InitiatorKind.User;

    public override string ToString() => IsUser ? "user:" + Value : Kind.ToString().ToLowerInvariant();
}
