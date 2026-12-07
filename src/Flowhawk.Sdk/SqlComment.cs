// SQL comment tags (sqlcommenter format) for query insights: the flow, step and service that sent a query, and
// the traceparent on sampled traces only, appended as a trailing comment. Same as the other SDKs. The Flowhawk
// collector reads them from pg_stat_activity, so database load and lock waits split by flow
// (docs/spec/product/query-insights.md). ADO.NET has no driver hook that may change the SQL, so queries are tagged
// with FlowhawkSdk.TagSql:
//   cmd.CommandText = FlowhawkSdk.TagSql("SELECT ...");
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Flowhawk.Sdk;

internal static partial class SqlComment
{
    sealed record Settings(bool On, string Service);

    static volatile Settings settings = new(true, "");

    [GeneratedRegex(@"/\*[^*]*='[^*]*\*/\s*;?\s*\z")]
    private static partial Regex Tagged();

    [GeneratedRegex(@"\s*;\s*\z")]
    private static partial Regex Trailing();

    /// <summary>Turns the tags on or off and sets the service name they carry (Init and AddFlowhawk do this).</summary>
    internal static void Set(bool on, string service) => settings = new(on, service);

    /// <summary>encodeURIComponent as JavaScript does it, then single quotes escaped (sqlcommenter).</summary>
    internal static string Enc(string v)
    {
        var b = new StringBuilder();
        foreach (var c in Encoding.UTF8.GetBytes(v))
        {
            if (c is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9' || "-_.!~*'()".Contains((char)c))
                b.Append((char)c);
            else
                b.Append('%').Append(c.ToString("X2"));
        }
        return b.ToString().Replace("'", "\\'");
    }

    /// <summary>The comment for an activity, e.g. /*flow='checkout',service='api',step='pay'*/, or "" outside a flow and trace.</summary>
    internal static string Comment(Activity? a)
    {
        var service = settings.Service;
        var fs = FlowTagger.FlowOf(a);
        var tags = new List<string>();
        if (fs is not null) tags.Add($"flow='{Enc(fs.Flow)}'");
        if (service != "") tags.Add($"service='{Enc(service)}'");
        if (fs is not null) tags.Add($"step='{Enc(fs.Step)}'");
        var rate = State.Config?.RateFor(fs?.Flow, DateTimeOffset.UtcNow) ?? 1;
        if (a is not null && a.TraceId != default && TailSampler.TraceHash(a.TraceId.ToHexString()) < rate)
            tags.Add($"traceparent='00-{a.TraceId.ToHexString()}-{a.SpanId.ToHexString()}-0{(int)(a.ActivityTraceFlags & ActivityTraceFlags.Recorded)}'");
        if (fs is null && tags.Count < 2) return ""; // only the service name: not worth changing the query text
        return "/*" + string.Join(",", tags) + "*/";
    }

    /// <summary>Appends the comment tags to a query, before a trailing semicolon. A query that already has tags, or
    /// tags turned off (FLOWHAWK_SQL_COMMENTS=off), is left as it is.</summary>
    internal static string Tag(string sql, Activity? a)
    {
        if (!settings.On || Tagged().IsMatch(sql)) return sql;
        var c = Comment(a);
        if (c == "") return sql;
        var m = Trailing().Match(sql);
        return m.Success ? $"{sql[..m.Index]} {c};" : $"{sql} {c}";
    }
}
