namespace BetterScene.Core;

/// <summary>
/// 一个明暗场景下的壁纸集合与轮换配置。
///
/// 为什么是"集合"而不是单张:Windows 桌面只有一张壁纸,所谓"浅色壁纸 / 深色壁纸"
/// 是靠切场景时重设实现的;同理"轮换"也是隔一段时间重设一张,不是系统幻灯片。
/// </summary>
public sealed class WallpaperSet
{
    /// <summary>候选项(图片绝对路径),按用户添加的顺序保存。</summary>
    public List<string> Items { get; set; } = new();

    /// <summary>是否按时间轮换。</summary>
    public bool Rotate { get; set; }

    /// <summary>轮换间隔(分钟)。0 表示不轮换。</summary>
    public int IntervalMinutes { get; set; } = 30;

    /// <summary>顺序(<see cref="WallpaperRotation.OrderSequential"/>)或随机(<see cref="WallpaperRotation.OrderShuffle"/>)。</summary>
    public string Order { get; set; } = WallpaperRotation.OrderSequential;

    /// <summary>当前正在使用的那一张在 <see cref="Items"/> 中的下标。</summary>
    public int Cursor { get; set; }

    /// <summary>上一次实际更换壁纸的时间(UTC,ISO-8601)。用于判断是否到期。</summary>
    public string LastChangeUtc { get; set; } = string.Empty;
}