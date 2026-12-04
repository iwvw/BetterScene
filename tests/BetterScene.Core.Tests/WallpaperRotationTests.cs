using BetterScene.Core;

namespace BetterScene.Core.Tests;

/// <summary>
/// 壁纸轮换的选片 / 推进 / 到期判断。
///
/// 这些规则错了表现很微妙（"删不掉的那张""明明开着轮换却不换""随机到同一张像没换"），
/// 所以把它们做成纯函数单独钉住。
/// </summary>
public class WallpaperRotationTests
{
    private static Func<string, bool> AllExisting => _ => true;

    private static WallpaperSet Set(params string[] items) => new()
    {
        Items = items.ToList(),
        IntervalMinutes = 30,
    };

    [Fact]
    public void Current_ReturnsNull_WhenEmpty()
    {
        Assert.Null(WallpaperRotation.Current(Set()));
    }

    [Fact]
    public void Current_ReturnsCursorItem()
    {
        WallpaperSet set = Set("a.jpg", "b.jpg", "c.jpg");
        set.Cursor = 1;

        Assert.Equal("b.jpg", WallpaperRotation.Current(set, AllExisting));
    }

    [Fact]
    public void Current_SkipsMissingFiles_AndFallsBackWhenCursorGone()
    {
        WallpaperSet set = Set("gone.jpg", "here.jpg");
        set.Cursor = 0;

        // 游标指向的那张已经不存在了，应当回退到第一张还存在的。
        Assert.Equal("here.jpg", WallpaperRotation.Current(set, path => path == "here.jpg"));
    }

    [Fact]
    public void Current_ReturnsNull_WhenNothingExists()
    {
        Assert.Null(WallpaperRotation.Current(Set("gone.jpg"), _ => false));
    }

    [Fact]
    public void IsRotating_RequiresFlagIntervalAndMoreThanOneItem()
    {
        WallpaperSet set = Set("a.jpg", "b.jpg");

        set.Rotate = false;
        Assert.False(WallpaperRotation.IsRotating(set));

        set.Rotate = true;
        set.IntervalMinutes = 0;
        Assert.False(WallpaperRotation.IsRotating(set));

        set.IntervalMinutes = 30;
        Assert.True(WallpaperRotation.IsRotating(set));

        set.Items = new List<string> { "a.jpg" };
        Assert.False(WallpaperRotation.IsRotating(set));
    }

    [Fact]
    public void IsDue_FalseUntilRecorded_ThenTrueAfterInterval()
    {
        WallpaperSet set = Set("a.jpg", "b.jpg");
        set.Rotate = true;

        DateTime now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);

        // 从未换过：先保持当前这张，不立刻跳。
        Assert.False(WallpaperRotation.IsDue(set, now));

        set.LastChangeUtc = now.ToString("O");
        Assert.False(WallpaperRotation.IsDue(set, now.AddMinutes(29)));
        Assert.True(WallpaperRotation.IsDue(set, now.AddMinutes(30)));
        Assert.True(WallpaperRotation.IsDue(set, now.AddHours(5)));
    }

    [Fact]
    public void IsDue_TreatsClockRollbackAsDue()
    {
        WallpaperSet set = Set("a.jpg", "b.jpg");
        set.Rotate = true;

        DateTime now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        set.LastChangeUtc = now.AddHours(2).ToString("O");

        Assert.True(WallpaperRotation.IsDue(set, now));
    }

    [Fact]
    public void NextDueUtc_IsLastPlusInterval()
    {
        WallpaperSet set = Set("a.jpg", "b.jpg");
        set.Rotate = true;

        DateTime now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        set.LastChangeUtc = now.ToString("O");

        Assert.Equal(now.AddMinutes(30), WallpaperRotation.NextDueUtc(set));
    }

    [Fact]
    public void Advance_Sequential_WalksInOrderAndWraps()
    {
        WallpaperSet set = Set("a.jpg", "b.jpg", "c.jpg");
        set.Order = WallpaperRotation.OrderSequential;
        DateTime now = DateTime.UtcNow;

        Assert.True(WallpaperRotation.Advance(set, now, AllExisting));
        Assert.Equal(1, set.Cursor);

        Assert.True(WallpaperRotation.Advance(set, now, AllExisting));
        Assert.Equal(2, set.Cursor);

        Assert.True(WallpaperRotation.Advance(set, now, AllExisting));
        Assert.Equal(0, set.Cursor);

        Assert.False(string.IsNullOrWhiteSpace(set.LastChangeUtc));
    }

    [Fact]
    public void Advance_Shuffle_NeverStaysOnSameItem()
    {
        WallpaperSet set = Set("a.jpg", "b.jpg", "c.jpg");
        set.Order = WallpaperRotation.OrderShuffle;
        set.Cursor = 1;

        var rng = new Random(1234);

        for (int i = 0; i < 50; i++)
        {
            int before = set.Cursor;
            Assert.True(WallpaperRotation.Advance(set, DateTime.UtcNow, AllExisting, rng));
            Assert.NotEqual(before, set.Cursor);
        }
    }

    [Fact]
    public void Advance_SkipsMissingFiles()
    {
        WallpaperSet set = Set("gone.jpg", "here.jpg", "also-gone.jpg");
        set.Order = WallpaperRotation.OrderSequential;
        set.Cursor = 0;

        Assert.True(WallpaperRotation.Advance(set, DateTime.UtcNow, path => path == "here.jpg"));
        Assert.Equal(1, set.Cursor);

        // 只剩一张可用，再推进还是它。
        Assert.True(WallpaperRotation.Advance(set, DateTime.UtcNow, path => path == "here.jpg"));
        Assert.Equal(1, set.Cursor);
    }

    [Fact]
    public void Advance_ReturnsFalse_WhenNothingUsable()
    {
        WallpaperSet set = Set("gone.jpg");
        Assert.False(WallpaperRotation.Advance(set, DateTime.UtcNow, _ => false));
    }

    [Fact]
    public void RemoveAt_KeepsCursorValid()
    {
        WallpaperSet set = Set("a.jpg", "b.jpg", "c.jpg");
        set.Cursor = 2;

        // 删掉前面的项，游标要跟着往前挪，仍然指着 c。
        WallpaperRotation.RemoveAt(set, 0);

        Assert.Equal(new[] { "b.jpg", "c.jpg" }, set.Items);
        Assert.Equal(1, set.Cursor);

        // 删掉游标所在（最后一张）之后，游标要夹回最后一张。
        WallpaperRotation.RemoveAt(set, 1);

        Assert.Equal(new[] { "b.jpg" }, set.Items);
        Assert.Equal(0, set.Cursor);
    }
}