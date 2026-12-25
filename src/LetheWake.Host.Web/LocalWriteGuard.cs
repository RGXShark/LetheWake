namespace LetheWake.Host.Web;

/// <summary>
/// The one local-write boundary shared by the W3 mapping save and the recovery write endpoints.
/// It delegates the base loopback/editor/origin rule to <see cref="LetheWakeWebApp.IsLocalEditor"/>
/// and only ever tightens it: a supplied <c>Referer</c> must have the exact same scheme://authority.
/// </summary>
internal static class LocalWriteGuard
{
    public const string LocalEditorOnly = "local_editor_only";

    public static bool Allows(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!LetheWakeWebApp.IsLocalEditor(http))
        {
            return false;
        }

        return HasSameOriginReferer(http);
    }

    public static IResult Forbidden(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { error = LocalEditorOnly, code = LocalEditorOnly },
            statusCode: StatusCodes.Status403Forbidden);
    }

    private static bool HasSameOriginReferer(HttpContext http)
    {
        var headers = http.Request.Headers;
        if (!headers.TryGetValue("Referer", out var values))
        {
            return true;
        }

        if (values.Count != 1)
        {
            return false;
        }

        var raw = values[0];
        if (string.IsNullOrWhiteSpace(raw) ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var referer))
        {
            return false;
        }

        var expected = $"{http.Request.Scheme}://{http.Request.Host}";
        // Uri.GetLeftPart(UriPartial.Authority) keeps userinfo, host and port and drops path,
        // query and fragment, so the comparison stays on the frozen scheme://authority boundary.
        return string.Equals(referer.GetLeftPart(UriPartial.Authority), expected,
            StringComparison.OrdinalIgnoreCase);
    }
}
