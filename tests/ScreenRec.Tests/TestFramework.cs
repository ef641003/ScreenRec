using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace ScreenRec.Tests;

/// <summary>
/// 外部パッケージに頼らない小さな試験の仕組み。
/// 分類: unit（純粋なロジック）、ffmpeg（FFmpeg が必要）、windows（Windows でだけ動く）、sync（Linux の仮想画面で音ズレを測る）。
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute
{
    public string Category { get; }
    public TestAttribute(string category = "unit") => Category = category;
}

public sealed class TestFailedException : Exception
{
    public TestFailedException(string message) : base(message) { }
}

/// <summary>この環境では実行できない試験（結果は「対象外」として数える）。</summary>
public sealed class TestSkippedException : Exception
{
    public TestSkippedException(string message) : base(message) { }
}

public static class Check
{
    public static void True(bool condition, string message = "", [CallerArgumentExpression(nameof(condition))] string? expr = null)
    {
        if (!condition) throw new TestFailedException($"条件が偽: {expr} {message}");
    }

    public static void False(bool condition, string message = "", [CallerArgumentExpression(nameof(condition))] string? expr = null)
    {
        if (condition) throw new TestFailedException($"条件が真: {expr} {message}");
    }

    public static void Equal<T>(T expected, T actual, string message = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new TestFailedException($"期待値 <{expected}> 実際 <{actual}> {message}");
    }

    public static void InRange(double value, double min, double max, string message = "")
    {
        if (double.IsNaN(value) || value < min || value > max)
            throw new TestFailedException($"値 {value:0.######} が範囲 [{min}, {max}] の外 {message}");
    }

    public static void Contains(string needle, string haystack, string message = "")
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
            throw new TestFailedException($"「{needle}」が含まれていない: {Shorten(haystack)} {message}");
    }

    public static void NotContains(string needle, string haystack, string message = "")
    {
        if (haystack.Contains(needle, StringComparison.Ordinal))
            throw new TestFailedException($"「{needle}」が含まれている: {Shorten(haystack)} {message}");
    }

    /// <summary>引数の並びの中に、連続した並び parts があること。</summary>
    public static void HasSequence(IReadOnlyList<string> args, params string[] parts)
    {
        for (int i = 0; i + parts.Length <= args.Count; i++)
        {
            bool match = true;
            for (int j = 0; j < parts.Length && match; j++)
                if (args[i + j] != parts[j]) match = false;
            if (match) return;
        }
        throw new TestFailedException($"引数に [{string.Join(" ", parts)}] が無い: {Shorten(string.Join(" ", args))}");
    }

    public static void Throws<TException>(Action action, string message = "") where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }
        throw new TestFailedException($"{typeof(TException).Name} が出るはずが出なかった {message}");
    }

    public static void Fail(string message) => throw new TestFailedException(message);

    public static void Skip(string reason) => throw new TestSkippedException(reason);

    private static string Shorten(string s) => s.Length <= 600 ? s : s[..600] + "…";
}

public static class TestRunner
{
    public static async Task<int> RunAsync(string[] args)
    {
        var categories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? filter = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--category" && i + 1 < args.Length)
            {
                foreach (string c in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    categories.Add(c);
            }
            else if (args[i] == "--filter" && i + 1 < args.Length)
            {
                filter = args[++i];
            }
        }
        if (categories.Count == 0) categories.Add("unit");

        var tests = Assembly.GetExecutingAssembly().GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Select(m => (Method: m, Attr: m.GetCustomAttribute<TestAttribute>()))
            .Where(x => x.Attr != null && (categories.Contains("all") || categories.Contains(x.Attr.Category)))
            .Where(x => filter == null || x.Method.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Attr!.Category == "unit" ? 0 : 1)
            .ThenBy(x => x.Method.DeclaringType!.Name, StringComparer.Ordinal)
            .ThenBy(x => x.Method.MetadataToken)
            .ToList();

        Console.WriteLine($"試験 {tests.Count} 件（分類: {string.Join(",", categories)}）");
        int passed = 0, failed = 0, skipped = 0;
        var failures = new List<string>();
        var total = Stopwatch.StartNew();

        foreach (var (method, attr) in tests)
        {
            string name = $"{method.DeclaringType!.Name}.{method.Name}";
            var sw = Stopwatch.StartNew();
            try
            {
                object? r = method.Invoke(null, null);
                if (r is Task task) await task.ConfigureAwait(false);
                passed++;
                Console.WriteLine($"  [OK]     {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                Exception inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                if (inner is TestSkippedException skip)
                {
                    skipped++;
                    Console.WriteLine($"  [対象外] {name}: {skip.Message}");
                }
                else
                {
                    failed++;
                    string detail = inner is TestFailedException ? inner.Message : inner.ToString();
                    failures.Add($"{name}: {detail}");
                    Console.WriteLine($"  [NG]     {name} ({sw.ElapsedMilliseconds} ms)");
                    Console.WriteLine("           " + detail.Replace("\n", "\n           "));
                }
            }
        }

        Console.WriteLine();
        Console.WriteLine($"結果: 成功 {passed} / 失敗 {failed} / 対象外 {skipped}（{total.Elapsed.TotalSeconds:0.0} 秒）");
        if (failures.Count > 0)
        {
            Console.WriteLine("失敗した試験:");
            foreach (string f in failures) Console.WriteLine("  - " + f.Split('\n')[0]);
        }
        return failed == 0 ? 0 : 1;
    }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        return await TestRunner.RunAsync(args).ConfigureAwait(false);
    }
}
