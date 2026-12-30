namespace PCConnect.Core.Versioning;

/// <summary>
/// Shared semver/base-version comparison helper that ignores optional leading
/// <c>v</c> prefixes and pre-release/build metadata suffixes (<c>-debug</c>,
/// <c>-test</c>, <c>+sha</c>).
/// </summary>
public static class ClientVersionComparer
{
    public static bool TryCompare(string? left, string? right, out int comparison)
    {
        comparison = 0;
        var a = ParseSegments(left);
        var b = ParseSegments(right);
        if (a is null || b is null)
        {
            return false;
        }

        var max = Math.Max(a.Length, b.Length);
        for (var i = 0; i < max; i++)
        {
            var leftPart = i < a.Length ? a[i] : 0;
            var rightPart = i < b.Length ? b[i] : 0;
            var cmp = leftPart.CompareTo(rightPart);
            if (cmp != 0)
            {
                comparison = cmp;
                return true;
            }
        }

        comparison = 0;
        return true;
    }

    public static string? Normalize(string? raw)
    {
        var segments = ParseSegments(raw);
        if (segments is null || segments.Length == 0)
        {
            return null;
        }

        // Trim a trailing 4th zero segment (e.g. Win32 "5.1.0.0" -> "5.1.0") while
        // keeping at least three segments when available.
        var count = segments.Length;
        while (count > 3 && segments[count - 1] == 0)
        {
            count--;
        }

        return string.Join('.', segments.Take(count));
    }

    private static int[]? ParseSegments(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var cleaned = raw.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
        {
            cleaned = cleaned[1..];
        }

        var suffixIndex = cleaned.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
        {
            cleaned = cleaned[..suffixIndex];
        }

        cleaned = cleaned.Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        var parts = cleaned.Split('.');
        var segments = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out var value) || value < 0)
            {
                return null;
            }

            segments[i] = value;
        }

        return segments;
    }
}
