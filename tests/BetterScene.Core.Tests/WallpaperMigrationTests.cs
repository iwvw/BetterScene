using System.Text.Json;
using BetterScene.Core;

namespace BetterScene.Core.Tests;

/// <summary>
/// 旧版单张壁纸 → 新结构（含按显示器覆盖）的迁移，以及 JSON 兼容。
///
/// 这里最容易踩的坑：
/// - 迁移完不清旧字段 → 用户删光后又"复活"；
/// - 老 JSON 形态读不出来 → 用户配置被静默清空。
/// </summary>
public class WallpaperMigrationTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new SceneWallpapersConverter() },
    };

    [Fact]
    public void MovesLegacyLightAndDarkIntoAll()
    {
        var settings = new AppSettings
        {
            LightWallpaper = "light.jpg",
            DarkWallpaper = "dark.jpg",
        };

        SettingsStore.MigrateWallpapers(settings);

        Assert.Equal(new[] { "light.jpg" }, settings.LightWallpapers.All.Items);
        Assert.Equal(new[] { "dark.jpg" }, settings.DarkWallpapers.All.Items);

        // 旧字段必须清空，否则下次启动会再迁一遍。
        Assert.Equal(string.Empty, settings.LightWallpaper);
        Assert.Equal(string.Empty, settings.DarkWallpaper);
    }

    [Fact]
    public void MigrationIsIdempotent()
    {
        var settings = new AppSettings { LightWallpaper = "light.jpg" };

        SettingsStore.MigrateWallpapers(settings);
        SettingsStore.MigrateWallpapers(settings);

        Assert.Single(settings.LightWallpapers.All.Items);
        Assert.Equal("light.jpg", settings.LightWallpapers.All.Items[0]);
    }

    [Fact]
    public void DoesNotDuplicateWhenAllAlreadyHasItems()
    {
        var settings = new AppSettings { LightWallpaper = "legacy.jpg" };
        settings.LightWallpapers.All.Items.AddRange(new[] { "a.jpg", "b.jpg" });

        SettingsStore.MigrateWallpapers(settings);

        Assert.Equal(new[] { "a.jpg", "b.jpg" }, settings.LightWallpapers.All.Items);
        Assert.Equal(string.Empty, settings.LightWallpaper);
    }

    [Fact]
    public void HandlesNullStructures()
    {
        var settings = new AppSettings
        {
            LightWallpapers = null!,
            DarkWallpapers = null!,
        };

        SettingsStore.MigrateWallpapers(settings);

        Assert.NotNull(settings.LightWallpapers);
        Assert.NotNull(settings.DarkWallpapers);
        Assert.Empty(settings.LightWallpapers.All.Items);
        Assert.Empty(settings.DarkWallpapers.All.Items);
    }

    [Fact]
    public void ReadsLegacyJsonShape_WhereObjectItselfIsAWallpaperSet()
    {
        // 0.2.21 及更早写出来的形态：整个对象就是一份 WallpaperSet。
        const string json = """
            { "items": ["a.jpg", "b.jpg"], "rotate": true, "intervalMinutes": 15,
              "order": "shuffle", "cursor": 1, "lastChangeUtc": "" }
            """;

        SceneWallpapers scene = JsonSerializer.Deserialize<SceneWallpapers>(json, Options)!;

        Assert.Equal(new[] { "a.jpg", "b.jpg" }, scene.All.Items);
        Assert.True(scene.All.Rotate);
        Assert.Equal(15, scene.All.IntervalMinutes);
        Assert.Equal(WallpaperRotation.OrderShuffle, scene.All.Order);
        Assert.Equal(1, scene.All.Cursor);
        Assert.Empty(scene.ByDisplay);
    }

    [Fact]
    public void RoundTripsNewShape_WithPerDisplayOverrides()
    {
        var scene = new SceneWallpapers();
        scene.All.Items.AddRange(new[] { "shared.jpg" });
        scene.All.Rotate = true;

        scene.ByDisplay[@"\\?\DISPLAY#AAA#1"] = new WallpaperSet
        {
            Items = { "aaa-only.jpg" },
            Rotate = false,
            IntervalMinutes = 60,
        };

        string json = JsonSerializer.Serialize(scene, Options);
        SceneWallpapers back = JsonSerializer.Deserialize<SceneWallpapers>(json, Options)!;

        Assert.Equal(new[] { "shared.jpg" }, back.All.Items);
        Assert.True(back.All.Rotate);

        Assert.True(back.ByDisplay.TryGetValue(@"\\?\DISPLAY#AAA#1", out WallpaperSet? restored));
        Assert.Equal(new[] { "aaa-only.jpg" }, restored!.Items);
        Assert.Equal(60, restored.IntervalMinutes);
    }

    [Fact]
    public void NullJsonObjectYieldsEmptyScene()
    {
        SceneWallpapers scene = JsonSerializer.Deserialize<SceneWallpapers>("null", Options)!;
        Assert.NotNull(scene);
        Assert.Empty(scene.All.Items);
    }
}

/// <summary>按显示器覆盖的解析规则。</summary>
public class SceneWallpapersTests
{
    private static SceneWallpapers WithOverride(string displayId, params string[] items)
    {
        var scene = new SceneWallpapers();
        var set = new WallpaperSet();
        set.Items.AddRange(items);
        scene.ByDisplay[displayId] = set;
        return scene;
    }

    [Fact]
    public void For_FallsBackToAll_WhenNoOverride()
    {
        var scene = new SceneWallpapers();
        scene.All.Items.Add("shared.jpg");

        Assert.Same(scene.All, scene.For(@"\\?\DISPLAY#AAA#1"));
        Assert.Same(scene.All, scene.For(string.Empty));
        Assert.Same(scene.All, scene.For(null));
    }

    [Fact]
    public void For_ReturnsOverride_WhenItHasItems()
    {
        SceneWallpapers scene = WithOverride(@"\\?\DISPLAY#AAA#1", "aaa.jpg");

        Assert.Equal("aaa.jpg", scene.For(@"\\?\DISPLAY#AAA#1").Items[0]);
        Assert.True(scene.HasOverride(@"\\?\DISPLAY#AAA#1"));
    }

    [Fact]
    public void For_IgnoresEmptyOverride()
    {
        // 空的覆盖 == 没配，应该走 All，否则那台屏会变成"没有壁纸"。
        SceneWallpapers scene = WithOverride(@"\\?\DISPLAY#AAA#1");
        scene.All.Items.Add("shared.jpg");

        Assert.Same(scene.All, scene.For(@"\\?\DISPLAY#AAA#1"));
        Assert.False(scene.HasOverride(@"\\?\DISPLAY#AAA#1"));
    }

    [Fact]
    public void HasAny_SeesOverridesToo()
    {
        var empty = new SceneWallpapers();
        Assert.False(empty.HasAny());

        Assert.True(WithOverride(@"\\?\DISPLAY#AAA#1", "aaa.jpg").HasAny());

        var allOnly = new SceneWallpapers();
        allOnly.All.Items.Add("shared.jpg");
        Assert.True(allOnly.HasAny());
    }

    [Fact]
    public void BaseId_StripsGuidSuffix()
    {
        const string monitorId = @"\\?\DISPLAY#AOC2708#5&37d6328&0&UID4356#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
        Assert.Equal(@"\\?\DISPLAY#AOC2708#5&37d6328&0&UID4356", SceneWallpapers.BaseId(monitorId));

        // 没有后缀的原样返回。
        Assert.Equal(@"\\?\DISPLAY#AAA#1", SceneWallpapers.BaseId(@"\\?\DISPLAY#AAA#1"));
        Assert.Equal(string.Empty, SceneWallpapers.BaseId(null));
    }
}