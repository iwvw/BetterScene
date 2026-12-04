using BetterScene.Core;

namespace BetterScene.Core.Tests;

/// <summary>
/// 旧版单张壁纸 → 新集合的迁移。
///
/// 这里最容易踩的坑是"迁移完不清旧字段"：用户把壁纸全删了，重启又被迁回来，
/// 表现为"删不掉的那张壁纸"。
/// </summary>
public class WallpaperMigrationTests
{
    [Fact]
    public void MovesLegacyLightAndDarkIntoCollections()
    {
        var settings = new AppSettings
        {
            LightWallpaper = "light.jpg",
            DarkWallpaper = "dark.jpg",
        };

        SettingsStore.MigrateWallpapers(settings);

        Assert.Equal(new[] { "light.jpg" }, settings.LightWallpapers.Items);
        Assert.Equal(new[] { "dark.jpg" }, settings.DarkWallpapers.Items);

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

        Assert.Single(settings.LightWallpapers.Items);
        Assert.Equal("light.jpg", settings.LightWallpapers.Items[0]);
    }

    [Fact]
    public void DoesNotDuplicateWhenCollectionAlreadyHasItems()
    {
        var settings = new AppSettings { LightWallpaper = "legacy.jpg" };
        settings.LightWallpapers.Items.AddRange(new[] { "a.jpg", "b.jpg" });

        SettingsStore.MigrateWallpapers(settings);

        Assert.Equal(new[] { "a.jpg", "b.jpg" }, settings.LightWallpapers.Items);
        Assert.Equal(string.Empty, settings.LightWallpaper);
    }

    [Fact]
    public void HandlesNullCollectionsAndEmptyLegacy()
    {
        var settings = new AppSettings
        {
            LightWallpapers = null!,
            DarkWallpapers = null!,
        };

        SettingsStore.MigrateWallpapers(settings);

        Assert.NotNull(settings.LightWallpapers);
        Assert.NotNull(settings.DarkWallpapers);
        Assert.Empty(settings.LightWallpapers.Items);
        Assert.Empty(settings.DarkWallpapers.Items);
    }
}