using System;
using System.Globalization;

namespace Hkm.Plugin.StaticFiles;

/// <summary>
/// One byte range from a <c>Range</c> header.
/// </summary>
/// <remarks>
/// <para>
/// ONE RANGE, NOT A SET, AND THAT IS DELIBERATE. A multi-range request is answered
/// with the whole file, which the specification permits — a server may always ignore
/// a Range header. Supporting several means a <c>multipart/byteranges</c> body, and
/// the only things that ask for one are a PDF reader fetching scattered pages and an
/// attacker: a request for ten thousand one-byte ranges makes the server build ten
/// thousand MIME parts, which was a real denial-of-service family in both Apache and
/// nginx. Falling back to 200 costs a rare client some bandwidth and removes the
/// whole class.
/// </para>
/// <para>
/// WHAT IT DOES SUPPORT is what resumable downloads and media seeking need:
/// <c>bytes=500-</c>, <c>bytes=0-499</c>, and the suffix form <c>bytes=-500</c>
/// meaning the last 500 bytes.
/// </para>
/// </remarks>
internal readonly struct RangeHeader
{
    private RangeHeader(bool partial, bool unsatisfiable, long start, long end)
    {
        IsPartial = partial;
        IsUnsatisfiable = unsatisfiable;
        Start = start;
        End = end;
    }

    /// <summary>Should the response be a 206 with a slice?</summary>
    public bool IsPartial { get; }

    /// <summary>Was a range asked for that the file cannot satisfy? Answer 416.</summary>
    public bool IsUnsatisfiable { get; }

    /// <summary>First byte, inclusive.</summary>
    public long Start { get; }

    /// <summary>Last byte, inclusive.</summary>
    public long End { get; }

    /// <summary>How many bytes the slice is.</summary>
    public long Length => IsPartial ? End - Start + 1 : 0;

    /// <summary>Send the whole file.</summary>
    public static RangeHeader Whole { get; } = new(partial: false, unsatisfiable: false, 0, 0);

    /// <summary>Parse the header against a known file length.</summary>
    public static RangeHeader Parse(string? header, long fileLength)
    {
        if (string.IsNullOrWhiteSpace(header) || fileLength <= 0)
        {
            return Whole;
        }

        const string Prefix = "bytes=";

        if (!header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            // An unknown range UNIT is ignored, not refused. "bytes" is the only unit
            // anything uses, and a 416 for a header the client sent speculatively
            // would break a request that would otherwise have worked.
            return Whole;
        }

        var spec = header.AsSpan(Prefix.Length).Trim();

        if (spec.IndexOf(',') >= 0)
        {
            // Several ranges. See the type's remarks: answered whole, on purpose.
            return Whole;
        }

        var dash = spec.IndexOf('-');

        if (dash < 0)
        {
            return Whole;
        }

        var fromSpan = spec[..dash].Trim();
        var toSpan = spec[(dash + 1)..].Trim();

        if (fromSpan.Length == 0)
        {
            // Suffix form: the last N bytes.
            if (!long.TryParse(toSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var fromEnd) || fromEnd == 0)
            {
                return new RangeHeader(partial: false, unsatisfiable: true, 0, 0);
            }

            // CLAMPED, NOT REFUSED. Asking for the last 5000 bytes of a 100-byte file
            // is a request for the whole file, and that is what a client resuming a
            // download it has lost track of actually sends.
            var clamped = Math.Min(fromEnd, fileLength);
            return new RangeHeader(partial: true, unsatisfiable: false, fileLength - clamped, fileLength - 1);
        }

        if (!long.TryParse(fromSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var start))
        {
            return new RangeHeader(partial: false, unsatisfiable: true, 0, 0);
        }

        if (start >= fileLength)
        {
            // PAST THE END IS A 416, not a clamp. The client believes the file is
            // larger than it is — usually because it changed under a resumed download
            // — and silently returning different bytes than it asked for would corrupt
            // the file it is assembling.
            return new RangeHeader(partial: false, unsatisfiable: true, 0, 0);
        }

        long end;

        if (toSpan.Length == 0)
        {
            end = fileLength - 1;
        }
        else if (!long.TryParse(toSpan, NumberStyles.None, CultureInfo.InvariantCulture, out end))
        {
            return new RangeHeader(partial: false, unsatisfiable: true, 0, 0);
        }
        else
        {
            // The end is clamped: "bytes=0-99999" on a 100-byte file is the whole file,
            // which is both legal and what a media player sends when it is probing.
            end = Math.Min(end, fileLength - 1);
        }

        if (end < start)
        {
            return new RangeHeader(partial: false, unsatisfiable: true, 0, 0);
        }

        // A range covering the whole file is answered as 200, not 206. Both are
        // correct; 200 lets a cache store it as the complete representation.
        if (start == 0 && end == fileLength - 1)
        {
            return Whole;
        }

        return new RangeHeader(partial: true, unsatisfiable: false, start, end);
    }
}
