using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterScene.Core;

/// <summary>
/// 一个明暗场景下、覆盖全部显示器的壁纸配置。
///
/// <see cref="All"/> 是兜底：所有没被单独指定的显示器都用它。
/// <see cref="ByDisplay"/> 按显示器 Id 覆盖——外接屏和内屏用途差别很大
/// （一台放风景、一台放纯色），全局一套表达不了这种差异。
/// </summary>
[JsonConverter(typeof(SceneWallpapersConverter))]
public sealed class SceneWallpapers
{
    /// <summary>兜底集合。</summary>
    public WallpaperSet All { get; set; } = new();

    /// <summary>
    /// 按显示器覆盖。键是<b>不带</b> <c>#{GUID}</c> 后缀的显示器 Id
    /// （和 <c>DisplayTarget.Id</c> 一致）。
    /// </summary>
    public Dictionary<string, WallpaperSet> ByDisplay { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>这台显示器该用哪一套：有非空覆盖就用它，否则用 <see cref="All"/>。</summary>
    public WallpaperSet For(string? displayId) =>
        !string.IsNullOrEmpty(displayId)
        && ByDisplay.TryGetValue(displayId, out WallpaperSet? set)
        && set.Items.Count > 0
            ? set
            : All;

    /// <summary>这台显示器是否有独立配置。</summary>
    public bool HasOverride(string? displayId) =>
        !string.IsNullOrEmpty(displayId)
        && ByDisplay.TryGetValue(displayId, out WallpaperSet? set)
        && set.Items.Count > 0;

    /// <summary>是否配置过任何壁纸。</summary>
    public bool HasAny() =>
        All.Items.Count > 0 || ByDisplay.Values.Any(set => set.Items.Count > 0);

    /// <summary>
    /// 壁纸接口给出的显示器 Id 带 <c>#{GUID}</c> 后缀（形如
    /// <c>\\?\DISPLAY#AOC2708#5&amp;...#{e6f07b5f-...}</c>），我们自己的显示器 Id 不带。
    /// 去掉后缀即可对上。
    /// </summary>
    public static string BaseId(string? monitorId)
    {
        if (string.IsNullOrEmpty(monitorId)) return string.Empty;

        int hash = monitorId.IndexOf("#{", StringComparison.Ordinal);
        return hash > 0 ? monitorId[..hash] : monitorId;
    }
}

/// <summary>
/// 兼容两种 JSON 形态：
/// - 0.2.21 及更早：整个对象就是一份 <see cref="WallpaperSet"/>（没有 all / byDisplay 键）；
/// - 现在：<c>{ "all": {...}, "byDisplay": {...} }</c>。
///
/// 不做这层兼容的话，老配置会被静默丢掉——反序列化看不到 all/byDisplay 就当空对象。
/// </summary>
public sealed class SceneWallpapersConverter : JsonConverter<SceneWallpapers>
{
    /// <summary>json 里是 null 时也走进来，返回一份空配置，省得调用方到处判空。</summary>
    public override bool HandleNull => true;

    public override SceneWallpapers Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return new SceneWallpapers();

        using JsonDocument doc = JsonDocument.ParseValue(ref reader);
        JsonElement root = doc.RootElement;

        var result = new SceneWallpapers();
        if (root.ValueKind != JsonValueKind.Object) return result;

        bool hasAll = root.TryGetProperty("all", out JsonElement all);

        // 旧格式：对象本身就是一份 WallpaperSet。
        if (!hasAll && root.TryGetProperty("items", out _))
        {
            result.All = root.Deserialize<WallpaperSet>(options) ?? new WallpaperSet();
            return result;
        }

        if (hasAll && all.ValueKind == JsonValueKind.Object)
        {
            result.All = all.Deserialize<WallpaperSet>(options) ?? new WallpaperSet();
        }

        if (root.TryGetProperty("byDisplay", out JsonElement byDisplay) && byDisplay.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in byDisplay.EnumerateObject())
            {
                WallpaperSet? set = property.Value.Deserialize<WallpaperSet>(options);
                if (set is not null) result.ByDisplay[property.Name] = set;
            }
        }

        return result;
    }

    public override void Write(Utf8JsonWriter writer, SceneWallpapers value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("all");
        JsonSerializer.Serialize(writer, value.All, options);

        writer.WritePropertyName("byDisplay");
        JsonSerializer.Serialize(writer, value.ByDisplay, options);

        writer.WriteEndObject();
    }
}