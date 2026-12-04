using System.Globalization;

namespace BetterScene.Core;

/// <summary>
/// 壁纸集合的选片与轮换规则。
///
/// 刻意做成纯函数(只依赖传入的集合、时间与"文件是否存在"的判定),
/// 这样轮换语义可以被单测钉住,不用真的去改桌面壁纸。
/// </summary>
public static class WallpaperRotation
{
    public const string OrderSequential = "sequential";
    public const string OrderShuffle = "shuffle";

    /// <summary>可选的轮换间隔(分钟)。0 表示不轮换。</summary>
    public static readonly (string Label, int Minutes)[] IntervalOptions =
    {
        ("不轮换", 0),
        ("15 分钟", 15),
        ("30 分钟", 30),
        ("1 小时", 60),
        ("2 小时", 120),
        ("6 小时", 360),
        ("12 小时", 720),
        ("1 天", 1440),
    };

    private static bool FileExists(string path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    /// <summary>是否配置了轮换(不检查文件是否存在)。</summary>
    public static bool IsRotating(WallpaperSet set) =>
        set.Rotate && set.IntervalMinutes > 0 && set.Items.Count > 1;

    /// <summary>仍存在的候选项下标,保持原顺序。</summary>
    public static List<int> ValidIndexes(IReadOnlyList<string> items, Func<string, bool>? exists = null)
    {
        exists ??= FileExists;

        var result = new List<int>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if (exists(items[i])) result.Add(i);
        }

        return result;
    }

    /// <summary>
    /// 当前应使用哪张壁纸;没有可用项时返回 null。
    /// 已被删除/移动的项会被跳过,游标失效时回退到第一张有效项。
    /// </summary>
    public static string? Current(WallpaperSet set, Func<string, bool>? exists = null)
    {
        List<int> valid = ValidIndexes(set.Items, exists);
        if (valid.Count == 0) return null;

        int cursor = valid.Contains(set.Cursor) ? set.Cursor : valid[0];
        return set.Items[cursor];
    }

    /// <summary>
    /// 距上次更换是否已到间隔。
    /// 从未更换过(LastChangeUtc 为空)视为未到期——开启轮换后先保持当前这张,
    /// 一个间隔之后再换,不至于一打开开关就跳一下。
    /// </summary>
    public static bool IsDue(WallpaperSet set, DateTime utcNow)
    {
        if (!IsRotating(set)) return false;
        if (!TryParseLast(set, out DateTime last)) return false;

        TimeSpan elapsed = utcNow - last;
        if (elapsed < TimeSpan.Zero) return true;
        return elapsed >= TimeSpan.FromMinutes(set.IntervalMinutes);
    }

    /// <summary>下一次该换壁纸的时刻;不轮换或没有记录时返回 null。</summary>
    public static DateTime? NextDueUtc(WallpaperSet set)
    {
        if (!IsRotating(set)) return null;
        if (!TryParseLast(set, out DateTime last)) return null;
        return last.AddMinutes(set.IntervalMinutes);
    }

    /// <summary>
    /// 推进到下一张(顺序或随机),并记下这次更换的时间。
    /// 找不到可用项时返回 false,游标与时间都不动。
    /// </summary>
    public static bool Advance(
        WallpaperSet set,
        DateTime utcNow,
        Func<string, bool>? exists = null,
        Random? rng = null)
    {
        List<int> valid = ValidIndexes(set.Items, exists);
        if (valid.Count == 0) return false;

        int next;

        if (string.Equals(set.Order, OrderShuffle, StringComparison.OrdinalIgnoreCase) && valid.Count > 1)
        {
            // 排除当前张,避免"随机到同一张"看起来像没换。
            var others = valid.Where(i => i != set.Cursor).ToList();
            next = others.Count > 0 ? others[(rng ?? Random.Shared).Next(others.Count)] : valid[0];
        }
        else
        {
            int position = valid.IndexOf(set.Cursor);
            next = valid[position < 0 ? 0 : (position + 1) % valid.Count];
        }

        set.Cursor = next;
        set.LastChangeUtc = utcNow.ToString("O");
        return true;
    }

    /// <summary>从集合里移除一个下标,并修正比它小的游标。</summary>
    public static void RemoveAt(WallpaperSet set, int index)
    {
        if (index < 0 || index >= set.Items.Count) return;

        set.Items.RemoveAt(index);

        if (set.Cursor > index) set.Cursor--;
        else if (set.Cursor >= set.Items.Count) set.Cursor = Math.Max(0, set.Items.Count - 1);
    }

    private static bool TryParseLast(WallpaperSet set, out DateTime lastUtc)
    {
        lastUtc = default;
        if (string.IsNullOrWhiteSpace(set.LastChangeUtc)) return false;

        if (!DateTime.TryParse(
                set.LastChangeUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTime parsed))
        {
            return false;
        }

        lastUtc = parsed.ToUniversalTime();
        return true;
    }
}