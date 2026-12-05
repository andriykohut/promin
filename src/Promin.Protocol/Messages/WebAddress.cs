namespace Promin.Protocol.Messages;

/// <summary>
/// Which addresses a PC opens for <see cref="OpenWebsite"/>: absolute <c>http</c> and <c>https</c> ones only, since
/// any other kind (<c>file:</c>, <c>ms-settings:</c>, an app's own) can start a program. The console PC and the agent PC
/// check with the same rule.
/// </summary>
public static class WebAddress
{
    public const int MaxLength = 2048;

    /// <summary>
    /// What a person typed as the address to send: trimmed, with <c>https://</c> in front when it names no scheme, then
    /// as <see cref="Check"/> gives it; null when that is not a web address.
    /// </summary>
    public static string? FromTyped(string typed)
    {
        var address = typed.Trim();
        var schemeEnd = address.IndexOf("://", StringComparison.Ordinal);
        var namesScheme = schemeEnd > 0 && Uri.CheckSchemeName(address[..schemeEnd]);
        return Check(namesScheme ? address : "https://" + address);
    }

    /// <summary>
    /// The address as a PC opens it, absolute and escaped, so it holds no quote or space; null unless it is an absolute
    /// <c>http</c> or <c>https</c> address with a host, of at most <see cref="MaxLength"/> characters.
    /// </summary>
    public static string? Check(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host.Length > 0
        && uri.AbsoluteUri.Length <= MaxLength
            ? uri.AbsoluteUri
            : null;
}
