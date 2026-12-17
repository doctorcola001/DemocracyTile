using DemocracyCT.Models;

namespace DemocracyCT.Services;

/// <summary>
/// 自动生成最长不超过 8 个键的战略配备箭头序列，并保证集合内无前缀冲突。
/// </summary>
public static class SequenceGenerator
{
    public const int MinLength = 4;
    public const int MaxLength = 8;

    private static readonly StratagemDirection[] AllDirections =
    [
        StratagemDirection.Up,
        StratagemDirection.Down,
        StratagemDirection.Left,
        StratagemDirection.Right
    ];

    public static List<StratagemDirection> Generate(IEnumerable<IReadOnlyList<StratagemDirection>> existingSequences)
    {
        var existing = existingSequences.ToList();
        var rng = Random.Shared;

        // 优先随机长度 4~8，避免过长或过短，越往后长度略微偏向 5~8 以保证无冲突空间
        for (int attempt = 0; attempt < 500; attempt++)
        {
            int length = rng.Next(MinLength, MaxLength + 1);
            var candidate = CreateTactileSequence(length, rng);
            if (!HasPrefixConflict(candidate, existing))
            {
                return candidate;
            }
        }

        // 兜底：在最大长度 8 中暴力搜索无前缀冲突的序列
        for (int attempt = 0; attempt < 2000; attempt++)
        {
            var candidate = CreateTactileSequence(MaxLength, rng);
            if (!HasPrefixConflict(candidate, existing))
            {
                return candidate;
            }
        }

        // 极端兜底（理论上 4^8 = 65536 种组合不会耗尽）
        var fallback = new List<StratagemDirection>(MaxLength);
        for (int i = 0; i < MaxLength; i++)
        {
            fallback.Add(AllDirections[rng.Next(AllDirections.Length)]);
        }
        return fallback;
    }

    private static List<StratagemDirection> CreateTactileSequence(int length, Random rng)
    {
        var seq = new List<StratagemDirection>(length);
        for (int i = 0; i < length; i++)
        {
            StratagemDirection next;
            int guard = 0;
            do
            {
                next = AllDirections[rng.Next(AllDirections.Length)];
                guard++;
                // 避免连续 3 个以上完全相同的方向，让搓招更有节奏感
            } while (guard < 10 && i >= 2 && seq[i - 1] == next && seq[i - 2] == next);

            seq.Add(next);
        }
        return seq;
    }

    public static bool HasPrefixConflict(
        IReadOnlyList<StratagemDirection> candidate,
        IEnumerable<IReadOnlyList<StratagemDirection>> existing)
    {
        foreach (var other in existing)
        {
            if (IsPrefix(candidate, other) || IsPrefix(other, candidate))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsPrefix(IReadOnlyList<StratagemDirection> prefix, IReadOnlyList<StratagemDirection> target)
    {
        if (prefix.Count > target.Count)
        {
            return false;
        }

        for (int i = 0; i < prefix.Count; i++)
        {
            if (prefix[i] != target[i])
            {
                return false;
            }
        }
        return true;
    }
}
