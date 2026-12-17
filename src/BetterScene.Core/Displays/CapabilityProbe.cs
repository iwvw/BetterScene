namespace BetterScene.Core.Displays;

/// <summary>
/// 探测一台显示器实际支持哪些 VCP 控制项，并把它做成可调控件。
///
/// 数据来源有两层，缺一不可：
///  1. DDC 能力串 vcp(...) —— 声明"支持哪些、可选值是什么"；
///  2. GetVCPFeature 实测     —— 验证真的能读，并拿到当前值与最大值。
/// 只有能力串没实测的项可能是假的（厂商常把不支持的项也写进去）。
/// </summary>
internal static class CapabilityProbe
{
    /// <summary>能力串里会出现、但不该顺手读的项（恢复出厂类是写操作）。</summary>
    private static readonly HashSet<byte> SkipProbe = new()
    {
        0x02, // 新版控制：返回位掩码，不是可调值
        0x04, // 恢复出厂设置
        0x05, // 恢复出厂亮度/对比度
        0x08, // 恢复出厂色彩
        0x0C,
    };

    public static DisplayCapabilities Probe(
        DisplayTarget target,
        DdcSession session,
        Func<Func<bool>, bool>? runStep = null)
    {
        // 非 DDC 后端没有 VCP 概念。
        if (target.Backend != DisplayBackend.Ddc)
        {
            return new DisplayCapabilities
            {
                DisplayId = target.Id,
                DisplayTitle = DisplayNaming.Title(target),
                Error = DescribeUnsupported(target.Backend),
            };
        }

        Func<Func<bool>, bool> runner = runStep ?? (static step => step());
        string capabilities = ReadCapabilitiesStepwise(target, session, "probe-capabilities", runner, out string? error);

        HashSet<byte> declared = capabilities.Length == 0
            ? new HashSet<byte>()
            : DdcOperations.ParseCapabilityCodes(capabilities);

        var items = new List<VcpCapability>();

        foreach (byte code in declared.OrderBy(c => c))
        {
            if (SkipProbe.Contains(code)) continue;

            uint current = 0;
            uint maximum = 0;
            bool ok = RunStep(target, session, "probe-capabilities", runner,
                handle => DdcOperations.Get(handle, code, out current, out maximum, out _),
                out _);

            items.Add(new VcpCapability
            {
                Code = code,
                Name = VcpTable.NameOf(code),
                Kind = VcpTable.KindOf(code),
                Hint = VcpTable.HintOf(code),
                Allowed = ReadAllowedValues(capabilities, code),
                Current = ok ? current : null,
                Maximum = ok ? maximum : null,
            });
        }

        return new DisplayCapabilities
        {
            DisplayId = target.Id,
            DisplayTitle = DisplayNaming.Title(target),
            HasCapabilityString = capabilities.Length > 0,
            RawCapabilities = capabilities,
            MccsVersion = DdcOperations.ReadMccsVersion(capabilities),
            Items = items,
            Error = capabilities.Length == 0
                ? (error ?? "该显示器未提供 DDC 能力串，只能列出已知项。")
                : null,
        };
    }

    /// <summary>读取制清单里的控制项，组装成 UI 可直接绑定的一组控件。</summary>
    public static DisplayControls ReadControls(
        DisplayTarget target,
        DdcSession session,
        Func<Func<bool>, bool>? runStep = null)
    {
        var result = new DisplayControls { DisplayId = target.Id };

        if (target.Backend != DisplayBackend.Ddc)
        {
            result.Error = DescribeUnsupported(target.Backend);
            return result;
        }

        Func<Func<bool>, bool> runner = runStep ?? (static step => step());
        string capabilities = ReadCapabilitiesStepwise(target, session, "read-controls", runner, out string? error);
        HashSet<byte> declared = capabilities.Length == 0
            ? new HashSet<byte>()
            : DdcOperations.ParseCapabilityCodes(capabilities);

        // 两轮：
        // 第一轮只读能力串声明过的项（快，通常够用）；
        // 第二轮把声明里没有的项也实测一遍。
        //
        // 为什么需要第二轮：能力串读取本身会偶发不完整（显示器忙时
        // 返回的字符串可能少几项），一旦声明残缺，那些真实支持的控制项
        // 就会被这层过滤直接跳过，表现为「电源开关突然不见了」。
        // 能力项是显示器的固有属性，扫一次就该扫全，不值得为了省
        // 几十毫秒去赌厂商的字符串。
        var seen = new HashSet<byte>();

        foreach (byte code in ControlCatalog.Codes)
        {
            if (declared.Count > 0 && !declared.Contains(code)) continue;
            if (!seen.Add(code)) continue;

            uint current = 0;
            uint maximum = 0;
            if (!RunStep(target, session, "read-controls", runner,
                handle => DdcOperations.Get(handle, code, out current, out maximum, out _),
                out _))
            {
                continue;
            }

            MonitorControl? control = BuildControl(target, code, current, maximum, capabilities);
            if (control is not null) result.Items.Add(control);
        }

        // 第二轮：补测声明里没提到的项。只对「有能力串但可能不完整」的情况做，
        // 完全读不到能力串时第一轮已经全测过了。
        if (declared.Count > 0)
        {
            foreach (byte code in ControlCatalog.Codes)
            {
                if (declared.Contains(code)) continue;
                if (!seen.Add(code)) continue;

                uint current = 0;
                uint maximum = 0;
                if (!RunStep(target, session, "read-controls", runner,
                    handle => DdcOperations.Get(handle, code, out current, out maximum, out _),
                    out _))
                {
                    continue;
                }

                MonitorControl? control = BuildControl(target, code, current, maximum, capabilities);
                if (control is not null) result.Items.Add(control);
            }
        }

        // 按控件形态分组排列：滑块 → 下拉框 → 按钮组。
        // 组内保持原有顺序(VCP 升序):那是稳定的,不会每次探测都变。
        // 用稳定排序(OrderBy)而不是 List.Sort(introsort 不稳定),以免列表变长后顺序抖动。
        var ordered = result.Items.OrderBy(i => KindOrder(i.Kind)).ToList();
        result.Items.Clear();
        result.Items.AddRange(ordered);

        if (result.Items.Count == 0)
        {
            result.Error = error ?? "该显示器没有可调的扩展控制项。";
        }

        return result;
    }

    private static bool RunStep(
        DisplayTarget target,
        DdcSession session,
        string stage,
        Func<Func<bool>, bool> runStep,
        Func<IntPtr, bool> work,
        out string? error)
    {
        string? stepError = null;
        bool ok = runStep(() =>
        {
            DdcSentinel.Begin(stage, target.Id);
            try
            {
                return DdcHandleScope.TryUse(target, session, work, out stepError);
            }
            finally
            {
                DdcSentinel.End();
            }
        });

        error = stepError;
        return ok;
    }

    private static string ReadCapabilitiesStepwise(
        DisplayTarget target,
        DdcSession session,
        string stage,
        Func<Func<bool>, bool> runStep,
        out string? error)
    {
        error = null;
        uint length = 0;
        bool ok = false;

        for (int attempt = 1; attempt <= 3 && !ok; attempt++)
        {
            if (attempt > 1) Thread.Sleep(100);
            ok = RunStep(target, session, stage, runStep,
                handle => NativeDdc.GetCapabilitiesStringLength(handle, out length),
                out error);
        }

        if (!ok || length == 0) return string.Empty;

        byte[] buffer = new byte[length + 1];
        ok = false;

        for (int attempt = 1; attempt <= 5 && !ok; attempt++)
        {
            if (attempt > 1) Thread.Sleep(100);
            ok = RunStep(target, session, stage, runStep,
                handle => NativeDdc.CapabilitiesRequestAndCapabilitiesReply(handle, buffer, length),
                out error);
        }

        return ok ? NativeDdc.ToUtf8(buffer) : string.Empty;
    }

    /// <summary>控件形态的排列优先级：滑块最常用，放最前；按钮组最少用，放最后。</summary>
    private static int KindOrder(ControlKind kind) => kind switch
    {
        ControlKind.Slider => 0,
        ControlKind.Choice => 1,
        ControlKind.Action => 2,
        _ => 3,
    };

    private static MonitorControl? BuildControl(
        DisplayTarget target, byte code, uint current, uint maximum, string capabilities)
    {
        List<uint> allowed = ReadAllowedValues(capabilities, code);

        var control = new MonitorControl
        {
            Code = code,
            Name = ControlCatalog.NameOf(code),
            Current = current,
            Persistent = ControlCatalog.IsPersistent(code),
        };

        switch (code)
        {
            case ControlCatalog.Contrast:
                control.Kind = ControlKind.Slider;
                control.Minimum = 0;
                control.Maximum = maximum == 0 ? 100 : maximum;
                return control;

            case ControlCatalog.Volume:
                control.Kind = ControlKind.Slider;
                control.Minimum = 0;
                control.Maximum = maximum == 0 ? 100 : maximum;
                return control;

            case ControlCatalog.ColorPreset:
                control.Kind = ControlKind.Choice;
                control.Choices = BuildChoices(allowed, ControlLabels.ForColorPreset);
                return control.Choices.Count > 0 ? control : null;

            case ControlCatalog.InputSource:
                control.Kind = ControlKind.Choice;
                control.Choices = BuildChoices(allowed, ControlLabels.ForInputSource);
                return control.Choices.Count > 0 ? control : null;

            case ControlCatalog.DisplayMode:
                control.Kind = ControlKind.Choice;
                control.Choices = BuildChoices(allowed, ControlLabels.ForDisplayMode);
                return control.Choices.Count > 0 ? control : null;

            case ControlCatalog.PowerMode:
                control.Kind = ControlKind.Action;
                // "开机"没有意义：显示器已经亮着才能点这个按钮。
                // 只保留会真正改变状态的选项。
                control.Choices = BuildChoices(allowed, ControlLabels.ForPowerMode)
                    .Where(c => c.Value != 0x01)
                    .ToList();
                return control.Choices.Count > 0 ? control : null;
        }

        return null;
    }

    private static List<ControlChoice> BuildChoices(List<uint> allowed, Func<uint, string> label)
    {
        var choices = new List<ControlChoice>(allowed.Count);

        foreach (uint value in allowed)
        {
            choices.Add(new ControlChoice { Value = value, Label = label(value) });
        }

        return choices;
    }

    public static bool Write(DisplayTarget target, DdcSession session, byte code, uint value, out string? error)
    {
        string? failure = null;
        bool ok = false;

        DdcSentinel.Begin("write-control", target.Id);
        try
        {
            ok = DdcHandleScope.TryUse(target, session, handle =>
            {
                bool written = DdcOperations.Set(handle, code, value, out int errorCode);

                if (!written)
                {
                    failure = DdcErrorClassifier.Describe(errorCode);
                    Log.Warn($"set vcp 0x{code:X2}={value} failed for {target.FirmwareId}: {failure}");
                }

                return written;
            }, out string? scopeError);

            if (!ok && failure is null) failure = scopeError;
        }
        finally
        {
            DdcSentinel.End();
        }

        error = failure;
        return ok;
    }

    private static string DescribeUnsupported(DisplayBackend backend) => backend switch
    {
        DisplayBackend.Wmi => "该显示器走 WMI 背光接口，不提供 DDC/CI 控制项。",
        DisplayBackend.Gamma => "该显示器只能软件调光，不支持硬件控制项。",
        _ => "该显示器不支持亮度控制，无法探测。",
    };

    /// <summary>
    /// 从能力串里读某个 VCP 声明的可选值，例如 "14(05 06 08 0B)" -> [5,6,8,11]。
    /// 没有括号的项返回空列表（表示是连续可调范围）。
    /// </summary>
    private static List<uint> ReadAllowedValues(string capabilities, byte code)
    {
        var values = new List<uint>();
        if (capabilities.Length == 0) return values;

        string token = code.ToString("X2");
        int start = capabilities.IndexOf("vcp(", StringComparison.OrdinalIgnoreCase);
        if (start < 0) return values;

        int open = capabilities.IndexOf('(', start);
        int close = capabilities.LastIndexOf(')');
        if (open < 0 || close <= open) return values;

        string body = capabilities[(open + 1)..close].Replace("\0", string.Empty);

        int index = 0;
        while (index < body.Length)
        {
            int hit = body.IndexOf(token, index, StringComparison.OrdinalIgnoreCase);
            if (hit < 0) break;

            bool leftOk = hit == 0 || IsSeparator(body[hit - 1]);
            int after = hit + 2;
            bool rightOk = after >= body.Length || IsSeparator(body[after]) || body[after] == '(';

            if (!leftOk || !rightOk)
            {
                index = hit + 1;
                continue;
            }

            if (after < body.Length && body[after] == '(')
            {
                int end = body.IndexOf(')', after);
                if (end > after)
                {
                    string inner = body[(after + 1)..end];
                    foreach (string part in inner.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (byte.TryParse(part, System.Globalization.NumberStyles.HexNumber, null, out byte value))
                        {
                            values.Add(value);
                        }
                    }
                }

                break;
            }

            // 命中的不是本项的表头(这个十六进制串恰好出现在前面某项的取值列表里),
            // 继续往后找真正的表头,否则这类枚举型控件会被静默丢掉。
            index = hit + 2;
        }

        return values;
    }

    private static bool IsSeparator(char c) => c is ' ' or '(' or '\t' or '\r' or '\n';
}
