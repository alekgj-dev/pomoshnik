using System.Diagnostics;
using System.Text;

namespace Pomoshnik;

/// <summary>
/// The Windows Search index as a second engine for find_documents: Search.CollatorDSO through ADO (COM late
/// binding, no package), one CONTAINS query per search term so the app knows which terms each file matched.
///
/// It must never block or hang the tool: every query runs on its own background thread, the caller waits at most
/// the given budget (2 s) and takes what has arrived; a query still running blocks new ones (they report "busy"),
/// and after an error the engine rests for a minute. The row loop is bounded and stops at the first error
/// (a PowerShell attempt that ignored an error looped forever on a stuck recordset). The index may miss new files
/// and Cyrillic stems; DocumentIndex merges these results with its own text cache.
/// </summary>
static class WindowsSearch
{
    public sealed record Term(int Index, IReadOnlyList<string> Prefixes);

    public sealed class Result
    {
        readonly Dictionary<string, HashSet<int>> _hits = new(StringComparer.OrdinalIgnoreCase);

        public void Add(string path, int term)
        {
            lock (_hits)
            {
                if (!_hits.TryGetValue(path, out var set)) _hits[path] = set = new HashSet<int>();
                set.Add(term);
            }
        }

        /// <summary>Full path → indexes of the terms it matched (a copy: a timed-out query may still be adding).</summary>
        public Dictionary<string, HashSet<int>> Hits()
        {
            lock (_hits) return _hits.ToDictionary(h => h.Key, h => new HashSet<int>(h.Value), StringComparer.OrdinalIgnoreCase);
        }
        public string Status { get; set; } = "ok";
        public long Milliseconds { get; set; }
        public int QueriesDone;
    }

    const int MaxRowsPerTerm = 200;
    static int _running; // query threads still alive
    static DateTime _restUntil = DateTime.MinValue;

    /// <summary>
    /// Runs the term queries in parallel (one thread and connection per term) and returns whatever arrived within
    /// the budget. Never throws.
    /// </summary>
    public static Result Query(IReadOnlyList<Term> terms, IReadOnlyList<string> scopes, IReadOnlyList<string> extensions,
                               DateTime? afterLocal, DateTime? beforeLocal, TimeSpan budget)
    {
        var result = new Result();
        var watch = Stopwatch.StartNew();
        if (terms.Count == 0) { result.Status = "no terms"; return result; }
        if (DateTime.UtcNow < _restUntil) { result.Status = "resting after an earlier failure"; return result; }
        if (Volatile.Read(ref _running) > 0) { result.Status = "busy (an earlier query is still running)"; return result; }

        var where = Where(scopes, extensions, afterLocal, beforeLocal);
        using var done = new CountdownEvent(terms.Count);
        var errors = new List<string>();
        foreach (var term in terms)
        {
            Interlocked.Increment(ref _running);
            var thread = new Thread(() =>
            {
                try { RunTerm(term, where, result); Interlocked.Increment(ref result.QueriesDone); }
                catch (Exception ex)
                {
                    lock (errors) errors.Add(ex.GetType().Name + ": " + ex.Message.Split('\n')[0].Trim());
                    _restUntil = DateTime.UtcNow.AddMinutes(1);
                }
                finally
                {
                    Interlocked.Decrement(ref _running);
                    try { done.Signal(); } catch (ObjectDisposedException) { } // the caller gave up and left
                }
            }) { IsBackground = true, Name = "WindowsSearch" };
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }
        bool finished = done.Wait(budget);
        lock (errors)
            result.Status = errors.Count > 0 ? "error: " + errors[0]
                : finished ? "ok"
                : $"timeout after {budget.TotalMilliseconds:0} ms ({Volatile.Read(ref result.QueriesDone)} of {terms.Count} terms answered)";
        // A timed-out thread keeps running and finishes by itself; until then new queries report "busy".
        result.Milliseconds = watch.ElapsedMilliseconds;
        return result;
    }

    static string Where(IReadOnlyList<string> scopes, IReadOnlyList<string> extensions, DateTime? afterLocal, DateTime? beforeLocal)
    {
        var where = new StringBuilder();
        where.Append('(').Append(string.Join(" OR ", scopes.Select(s => $"SCOPE='file:{Sql(s.Replace('\\', '/'))}'"))).Append(')');
        if (extensions.Count > 0)
            where.Append(" AND (").Append(string.Join(" OR ", extensions.Select(e => $"System.FileExtension = '{Sql(e)}'"))).Append(')');
        // DateModified is stored in UTC; one day of slack, the exact filter is applied by the caller.
        if (afterLocal is { } a) where.Append($" AND System.DateModified >= '{a.ToUniversalTime().AddDays(-1):yyyy-MM-dd HH:mm:ss}'");
        if (beforeLocal is { } b) where.Append($" AND System.DateModified <= '{b.ToUniversalTime().AddDays(1):yyyy-MM-dd HH:mm:ss}'");
        return where.ToString();
    }

    static void RunTerm(Term term, string where, Result result)
    {
        var type = Type.GetTypeFromProgID("ADODB.Connection") ?? throw new InvalidOperationException("ADODB is not available");
        dynamic connection = Activator.CreateInstance(type)!;
        try
        {
            connection.ConnectionTimeout = 2;
            connection.CommandTimeout = 2;
            connection.Open("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
            var contains = string.Join(" OR ", term.Prefixes.Select(p => $"\"{p.Replace("\"", "")}\""));
            var sql = $"SELECT TOP {MaxRowsPerTerm} System.ItemPathDisplay FROM SystemIndex WHERE {where} AND CONTAINS(*, '{Sql(contains)}')";
            dynamic recordset = connection.Execute(sql);
            try
            {
                int rows = 0;
                while (rows++ < MaxRowsPerTerm && !(bool)recordset.EOF)
                {
                    var path = recordset.Fields.Item("System.ItemPathDisplay").Value as string;
                    if (path is { Length: > 0 }) result.Add(path, term.Index);
                    recordset.MoveNext();
                }
            }
            finally
            {
                try { recordset.Close(); } catch (Exception) { }
            }
        }
        finally
        {
            try { connection.Close(); } catch (Exception) { }
        }
    }

    static string Sql(string text) => text.Replace("'", "''");
}
