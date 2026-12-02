using System.Text;

namespace CqrsLens.Tests.Properties;

/// <summary>
/// Deterministic seeded PRNG, composable generators, shrinking helpers, and
/// property-check harness with zero external package dependencies.
/// </summary>
internal sealed class Rng
{
    private ulong _state;

    public Rng(int seed)
    {
        _state = (ulong)(uint)seed ^ 0x9E3779B97F4A7C15UL;
        if (_state == 0) _state = 0x123456789ABCDEF0UL;
    }

    public ulong NextU64()
    {
        var z = (_state += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public int Int(int minInclusive, int maxInclusive)
    {
        if (minInclusive >= maxInclusive) return minInclusive;
        var span = (ulong)(long)maxInclusive - (ulong)(long)minInclusive + 1UL;
        return (int)((long)minInclusive + (long)(NextU64() % span));
    }

    public bool Bool(double pTrue = 0.5)
        => (NextU64() >> 11) * (1.0 / (1UL << 53)) < pTrue;

    public T Pick<T>(IReadOnlyList<T> items)
        => items[Int(0, items.Count - 1)];

    public List<T> Shuffle<T>(IEnumerable<T> source)
    {
        var list = source.ToList();
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = Int(0, i);
            (list[i], list[j]) = (list[j], list[i]);
        }
        return list;
    }

    public string Ident(string prefix = "Sym", int suffixDigits = 4)
    {
        var sb = new StringBuilder(prefix.Length + 8);
        sb.Append(prefix);
        sb.Append((char)('A' + Int(0, 25)));
        for (var i = 0; i < suffixDigits; i++)
            sb.Append((char)('a' + Int(0, 25)));
        sb.Append(Int(10, 999));
        return sb.ToString();
    }

    public string StringFrom(string alphabet, int minLen, int maxLen)
    {
        var len = Int(minLen, maxLen);
        var chars = new char[len];
        for (var i = 0; i < len; i++)
            chars[i] = alphabet[Int(0, alphabet.Length - 1)];
        return new string(chars);
    }
}

internal delegate T Gen<out T>(Rng rng);

internal static class Prop
{
    public const int DefaultSeed = 0x5EED2026;

    public static void Check<T>(
        string name,
        Gen<T> gen,
        Action<T> assertion,
        int trials = 25,
        Func<T, IEnumerable<T>>? shrink = null,
        int seed = DefaultSeed)
    {
        var master = new Rng(seed ^ Fnv1aHash(name));
        for (var t = 0; t < trials; t++)
        {
            var trialSeed = unchecked((int)master.NextU64());
            var input = gen(new Rng(trialSeed));
            try
            {
                assertion(input);
            }
            catch (Exception ex)
            {
                var (shrunk, shrunkEx) = shrink is null
                    ? (input, ex)
                    : ShrinkMinimal(input, ex, assertion, shrink);

                throw new InvalidOperationException(
                    $"Property '{name}' falsified on trial {t + 1}/{trials} (seed=0x{seed:X8}, trialSeed=0x{trialSeed:X8}).\n" +
                    $"Counterexample: {FormatValue(shrunk)}\n" +
                    $"Failure: {shrunkEx.GetType().Name}: {shrunkEx.Message}",
                    shrunkEx);
            }
        }
    }

    private static (T Value, Exception Error) ShrinkMinimal<T>(
        T current,
        Exception currentEx,
        Action<T> assertion,
        Func<T, IEnumerable<T>> shrink)
    {
        var best = current;
        var bestEx = currentEx;
        for (var depth = 0; depth < 32; depth++)
        {
            var improved = false;
            foreach (var cand in shrink(best).Take(20))
            {
                try
                {
                    assertion(cand);
                }
                catch (Exception candEx)
                {
                    best = cand;
                    bestEx = candEx;
                    improved = true;
                    break;
                }
            }
            if (!improved) break;
        }
        return (best, bestEx);
    }

    private static int Fnv1aHash(string s)
    {
        unchecked
        {
            var h = 2166136261U;
            foreach (var c in s) { h ^= c; h *= 16777619U; }
            return (int)h;
        }
    }

    public static IEnumerable<int> ShrinkInt(int n)
    {
        if (n == 0) yield break;
        yield return 0;
        if (n < 0) yield return -n;
        var step = n / 2;
        while (step != 0 && Math.Abs(step) < Math.Abs(n))
        {
            yield return step;
            step /= 2;
        }
    }

    public static IEnumerable<string> ShrinkString(string s)
    {
        if (s.Length == 0) yield break;
        yield return string.Empty;
        if (s.Length > 1)
        {
            yield return s[..(s.Length / 2)];
            yield return s[(s.Length / 2)..];
            for (var i = 0; i < Math.Min(s.Length, 8); i++)
                yield return s.Remove(i, 1);
        }
    }

    public static IEnumerable<List<T>> ShrinkList<T>(List<T> items)
    {
        if (items.Count == 0) yield break;
        yield return new List<T>();
        if (items.Count > 1)
        {
            yield return items.Take(items.Count / 2).ToList();
            for (var i = 0; i < Math.Min(items.Count, 8); i++)
            {
                var copy = new List<T>(items);
                copy.RemoveAt(i);
                yield return copy;
            }
        }
    }

    private static string FormatValue<T>(T value)
    {
        if (value is null) return "<null>";
        var text = value.ToString() ?? string.Empty;
        return text.Length <= 400 ? text : text[..400] + "...";
    }
}

internal sealed class TempSolutionScope : IDisposable
{
    public string Root { get; }

    public TempSolutionScope(string prefix = "cqrslens-prop")
    {
        Root = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Root);
    }

    public string Write(string relativePath, string content)
    {
        var full = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return full;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
    }
}
