using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Qwen4Shell;

public partial class MainWindow : Window
{
    // ---- 路径约定（与项目结构一致） ----
    // 项目根目录：优先环境变量 QWEN4_ROOT；否则从 exe 位置向上找含 gui\ 与 strata-q4\ 的目录；兜底 C:\qwen4
    private static readonly string Root = ResolveRoot();
    private static readonly string StrataHome = ResolveStrataHome();
    private static readonly string MasterProfile = Path.Combine(Root, @"strata-q4\run-profile.json");
    private static readonly string BackupDir = Path.Combine(Root, "backup");
    private static readonly string PresetDir = Path.Combine(Root, @"gui\presets");
    private static readonly string ModelDir = Path.Combine(Root, @"gui\models");
    private static readonly string GuiDir = Path.Combine(Root, "gui");
    private static readonly string LogDir = Path.Combine(Root, "logs");
    private static readonly string EngineLog = Path.Combine(Root, @"logs\strata-serve.log");
    private static readonly string GuiLogFile = Path.Combine(Root, @"gui\gui.log");
    private static readonly string UiSettingsFile = Path.Combine(Root, @"gui\ui-settings.json");
    private static readonly string StrataRoot = Path.Combine(StrataHome, @"terminal\0.1.78");
    private static readonly string InstallCfg = Path.Combine(
        StrataHome, @"install\strata-qwen4-35b-a3b-iq4xs.json");

    private static string ResolveRoot()
    {
        var env = Environment.GetEnvironmentVariable("QWEN4_ROOT");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env.TrimEnd('\\', '/');
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            if (Directory.Exists(Path.Combine(d.FullName, "gui")) && Directory.Exists(Path.Combine(d.FullName, "strata-q4")))
                return d.FullName;
        }
        return @"C:\qwen4";
    }

    private static string ResolveStrataHome()
    {
        var env = Environment.GetEnvironmentVariable("STRATA_HOME");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return env.TrimEnd('\\', '/');
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Strata");
    }

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private static readonly Regex NumberRx = new(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

    private static readonly HashSet<string> ModelPathFlags = new()
    {
        "--pack", "--native", "--native-dense-gguf", "--ple-gguf", "--expert-profile"
    };
    private static readonly string[] ModelTopKeys =
    {
        "exe", "cwd", "arch", "lib_dirs", "gpu", "gpus_asked",
        "tokenizer", "model_name", "shape_title", "qwen4_mtp"
    };
    private static readonly string[] ModelVisionKeys = { "model", "mmproj", "exe" };
    private static readonly string[] ParamTopKeys =
    {
        "port", "drafting", "thinking", "qwen4_mtp_mode",
        "env", "memory_guard", "engine_silence_s", "user_args"
    };
    private static readonly string[] ParamVisionKeys = { "gpu", "max_tokens", "threads" };

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _logTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    private JsonObject? _profile;
    private string _savedCanon = "";
    private string _host = "0.0.0.0";
    private string _apiKey = "";
    private string _gpuText = "显存：尚未读取";
    private double _availGb = -1;
    private bool _updating;
    private bool _starting;
    private bool _running;
    private bool _portBusy;
    private bool _wasRunning;
    private int _runGen;

    private sealed class PickItem
    {
        public string FilePath { get; init; } = "";
        public string Label { get; init; } = "";
        public bool IsCustom { get; init; }
        public override string ToString() => Label;
    }

    public MainWindow()
    {
        InitializeComponent();
        Loaded += OnWindowLoaded;
        Closing += (_, _) => SaveUiSettings();
        _statusTimer.Tick += async (_, _) =>
        {
            await RefreshStatusAsync();
            UpdateMemoryUI();
        };
        _logTimer.Tick += (_, _) =>
        {
            if (MainTabs.SelectedIndex == 2 && ChkAutoLog.IsChecked == true) RefreshLogView();
        };
    }

    private async void OnWindowLoaded(object? sender, RoutedEventArgs e)
    {
        LoadUiSettings();
        LoadModelList();
        LoadPresetList();
        LoadProfileIntoUi();
        DetectCurrentCombo();
        FillControlsFromProfile();
        UpdateModelHint();
        var mLabel = CmbModel.SelectedItem is PickItem mItem ? mItem.Label : "(无)";
        var pLabel = CmbPreset.SelectedItem is PickItem pItem ? pItem.Label : "(无)";
        Log($"已载入 {CmbModel.Items.Count} 个模型、{CmbPreset.Items.Count} 个参数档位；当前识别：{mLabel} × {pLabel}");
        _savedCanon = _profile is null ? "" : Canonical(BuildUpdatedProfile() ?? _profile);
        RefreshAllSummaries();
        RefreshLogView();

        _statusTimer.Start();
        _logTimer.Start();
        await RefreshStatusAsync();
        _ = RefreshGpuAsync();

        if (Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)))
        {
            Log("检测到 --autostart，自动启动服务");
            StartService();
        }
    }

    // ================= 模型 × 参数 =================

    private void LoadModelList()
    {
        _updating = true;
        CmbModel.Items.Clear();
        try
        {
            if (Directory.Exists(ModelDir))
            {
                foreach (var f in Directory.GetFiles(ModelDir, "*.json").OrderBy(f => f))
                    CmbModel.Items.Add(new PickItem { FilePath = f, Label = ReadLabel(f, "_model_label") });
            }
            else Log($"模型目录不存在: {ModelDir}");
            if (CmbModel.Items.Count > 0) CmbModel.SelectedIndex = 0;
        }
        catch (Exception ex) { Log($"载入模型失败: {ex.Message}"); }
        _updating = false;
    }

    private void LoadPresetList()
    {
        _updating = true;
        CmbPreset.Items.Clear();
        try
        {
            if (Directory.Exists(PresetDir))
            {
                foreach (var f in Directory.GetFiles(PresetDir, "*.json").OrderBy(f => f))
                    CmbPreset.Items.Add(new PickItem { FilePath = f, Label = PresetLabelWithEstimate(f) });
            }
            else Log($"参数档目录不存在: {PresetDir}");
            if (CmbPreset.Items.Count > 0) CmbPreset.SelectedIndex = 0;
        }
        catch (Exception ex) { Log($"载入参数档失败: {ex.Message}"); }
        _updating = false;
    }

    private static string ReadLabel(string path, string key)
    {
        string label = Path.GetFileNameWithoutExtension(path);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty(key, out var lb) &&
                lb.GetString() is { Length: > 0 } s) label = s;
        }
        catch { /* 坏档用文件名兜底 */ }
        return label;
    }

    private static JsonObject? ReadJsonObject(string path)
    {
        try { return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject; }
        catch { return null; }
    }

    /// <summary>读取母本配置；找不到时界面保持空配置状态。</summary>
    private void LoadProfileIntoUi()
    {
        try
        {
            if (!File.Exists(MasterProfile))
            {
                Log($"未找到母本配置: {MasterProfile}");
                return;
            }
            var obj = ReadJsonObject(MasterProfile);
            if (obj is null) { Log("配置解析失败"); return; }
            _profile = obj;
            Log($"已载入当前配置: {MasterProfile}");
        }
        catch (Exception ex) { Log($"载入失败: {ex.Message}"); }
    }

    /// <summary>从母本推断真实的模型与档位（按完整参数签名比对，避免多个同上下文档误判）。</summary>
    private void DetectCurrentCombo()
    {
        if (_profile is null) return;
        try
        {
            _updating = true;
            var masterArgs = _profile["args"] as JsonArray;
            var masterPack = GetArg(masterArgs, "--pack") ?? "";
            var masterModelName = _profile["model_name"]?.ToString() ?? "";
            int selModel = -1;
            for (int i = 0; i < CmbModel.Items.Count; i++)
            {
                if (CmbModel.Items[i] is not PickItem pi) continue;
                var mo = ReadJsonObject(pi.FilePath);
                if (mo is null) continue;
                var pack = GetArg(mo["args"] as JsonArray, "--pack") ?? "";
                var name = mo["model_name"]?.ToString() ?? "";
                if (string.Equals(Norm(pack), Norm(masterPack), StringComparison.OrdinalIgnoreCase) ||
                    (masterPack.Length == 0 && name == masterModelName))
                {
                    selModel = i;
                    break;
                }
            }
            if (selModel < 0) selModel = 0;
            if (CmbModel.Items.Count > 0) CmbModel.SelectedIndex = selModel;

            int selPreset = -1;
            if (selModel >= 0 && CmbModel.SelectedItem is PickItem mi)
            {
                var mo = ReadJsonObject(mi.FilePath);
                var masterSig = ProfileSignature(_profile);
                var masterLoose = LooseSignature(_profile);
                if (mo is not null)
                {
                    // 第一轮：严格签名（含 env / memory_guard / vision 阈值）
                    for (int i = 0; i < CmbPreset.Items.Count; i++)
                    {
                        if (CmbPreset.Items[i] is not PickItem pp || pp.IsCustom) continue;
                        var po = ReadJsonObject(pp.FilePath);
                        if (po is null) continue;
                        if (ProfileSignature(ComposeObjects(mo, po)) == masterSig) { selPreset = i; break; }
                    }
                    // 第二轮：宽松签名（只看参数与草稿器；母本多带 env 等字段时仍归到该档位）
                    if (selPreset < 0)
                    {
                        for (int i = 0; i < CmbPreset.Items.Count; i++)
                        {
                            if (CmbPreset.Items[i] is not PickItem pp || pp.IsCustom) continue;
                            var po = ReadJsonObject(pp.FilePath);
                            if (po is null) continue;
                            if (LooseSignature(ComposeObjects(mo, po)) == masterLoose) { selPreset = i; break; }
                        }
                    }
                }
            }
            if (selPreset >= 0)
            {
                CmbPreset.SelectedIndex = selPreset;
            }
            else if (CmbPreset.Items.Count > 0)
            {
                var custom = new PickItem { FilePath = "", Label = "（当前配置 · 自定义覆盖）", IsCustom = true };
                CmbPreset.Items.Add(custom);
                CmbPreset.SelectedIndex = CmbPreset.Items.Count - 1;
            }
            _updating = false;
        }
        catch (Exception ex)
        {
            _updating = false;
            Log($"识别当前档位失败: {ex.Message}");
        }
    }

    private void OnModelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        ComposeFromSelection();
        UpdateModelHint();
        RefreshAllSummaries();
    }

    private void OnPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        ComposeFromSelection();
        RefreshAllSummaries();
    }

    private void UpdateModelHint()
    {
        if (CmbModel.SelectedItem is not PickItem mi) { ModelHint.Text = "未选择模型"; return; }
        try
        {
            var mo = ReadJsonObject(mi.FilePath);
            var title = mo?["shape_title"]?.ToString() ?? "";
            var name = mo?["model_name"]?.ToString() ?? "";
            ModelHint.Text = title.Length > 0 ? $"{name}\n{title}" : name;
        }
        catch { ModelHint.Text = mi.Label; }
    }

    /// <summary>按当前选择的模型+档位重新组合（不修改已保存母本）。</summary>
    private void ComposeFromSelection()
    {
        if (CmbModel.SelectedItem is not PickItem mi || CmbPreset.SelectedItem is not PickItem pi) return;
        if (pi.IsCustom) return;
        var mo = ReadJsonObject(mi.FilePath);
        var po = ReadJsonObject(pi.FilePath);
        if (mo is null || po is null) { Log("模型/参数文件解析失败"); return; }
        var composed = ComposeObjects(mo, po);
        if (int.TryParse(TxtPort.Text.Trim(), out var port)) composed["port"] = port;
        _profile = composed;
        FillControlsFromProfile();
    }

    /// <summary>模型骨架 + 参数覆盖 = 完整 run-profile（与 verify_compose.py 同规则）。</summary>
    private static JsonObject ComposeObjects(JsonObject model, JsonObject preset)
    {
        var result = (JsonObject)JsonNode.Parse(model.ToJsonString())!;
        result.Remove("_model_label");
        foreach (var k in ParamTopKeys)
            if (preset.TryGetPropertyValue(k, out var v) && v is not null)
                result[k] = v.DeepClone();

        var mParsed = ParseArgs(model["args"] as JsonArray);
        var pParsed = ParseArgs(preset["args"] as JsonArray);
        var paramMap = new Dictionary<string, string?>();
        var paramOrder = new List<string>();
        var switches = new List<string>();
        foreach (var (flag, val) in pParsed)
        {
            if (ModelPathFlags.Contains(flag)) continue;
            if (val is not null)
            {
                if (!paramMap.ContainsKey(flag)) paramOrder.Add(flag);
                paramMap[flag] = val;
            }
            else switches.Add(flag);
        }

        var final = new List<(string Flag, string? Val)>();
        foreach (var (flag, val) in mParsed)
        {
            if (paramMap.ContainsKey(flag)) continue;
            final.Add((flag, val));
        }
        foreach (var flag in paramOrder) final.Add((flag, paramMap[flag]));
        foreach (var sw in switches)
            if (!final.Any(x => x.Flag == sw)) final.Add((sw, null));

        if (preset["vision"] is JsonObject pv)
        {
            var vv = result["vision"] as JsonObject ?? new JsonObject();
            foreach (var k in ParamVisionKeys)
                if (pv.TryGetPropertyValue(k, out var val) && val is not null)
                    vv[k] = val.DeepClone();
            result["vision"] = vv;
        }
        else result.Remove("vision");

        var arr = new JsonArray();
        foreach (var (flag, val) in final)
        {
            arr.Add(flag);
            if (val is not null) arr.Add(val);
        }
        result["args"] = arr;
        return result;
    }

    // ================= 参数读写与辅助 =================

    private static List<(string Flag, string? Val)> ParseArgs(JsonArray? arr)
    {
        var list = new List<(string, string?)>();
        if (arr is null) return list;
        for (int i = 0; i < arr.Count;)
        {
            var t = arr[i]?.ToString() ?? "";
            if (!t.StartsWith("--")) { i++; continue; }
            if (i + 1 < arr.Count)
            {
                var n = arr[i + 1]?.ToString() ?? "";
                if (!n.StartsWith("--"))
                {
                    list.Add((t, n));
                    i += 2;
                    continue;
                }
            }
            list.Add((t, null));
            i++;
        }
        return list;
    }

    private static Dictionary<string, string?> ArgsMap(JsonArray? args)
    {
        var d = new Dictionary<string, string?>();
        foreach (var (flag, val) in ParseArgs(args)) d[flag] = val;
        return d;
    }

    private static string? GetArg(JsonArray? args, string flag)
    {
        ArgsMap(args).TryGetValue(flag, out var v);
        return v;
    }

    private static bool HasFlag(JsonArray? args, string flag) =>
        ParseArgs(args).Any(x => x.Flag == flag);

    private static void SetArgValue(JsonArray args, string flag, string value)
    {
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (args[i]?.ToString() == flag)
            {
                if (i + 1 < args.Count && !(args[i + 1]?.ToString() ?? "").StartsWith("--"))
                    args[i + 1] = value;
                else
                    args.Insert(i + 1, value);
                return;
            }
        }
        args.Add(flag);
        args.Add(value);
    }

    private static void RemoveFlag(JsonArray args, string flag)
    {
        for (int i = args.Count - 1; i >= 0; i--)
        {
            if (args[i]?.ToString() != flag) continue;
            args.RemoveAt(i);
            if (i < args.Count && !(args[i]?.ToString() ?? "").StartsWith("--"))
                args.RemoveAt(i);
        }
    }

    private static string Norm(string p) => p.Replace('\\', '/');

    /// <summary>把当前界面值写入 profile 对象（不含 host/api-key，它们在 UI 设置里）。</summary>
    private void ApplyControlsToProfile(JsonObject d)
    {
        if (d["args"] is not JsonArray args)
        {
            args = new JsonArray();
            d["args"] = args;
        }

        var ctx = ComboPrefix(CmbContext);
        if (ctx.Length > 0) SetArgValue(args, "--max-context", ctx);
        var kv = ComboPrefix(CmbKv);
        if (kv.Length > 0) SetArgValue(args, "--kv", kv);
        var rk = TxtRamKeep.Text.Trim();
        if (NumberRx.IsMatch(rk)) SetArgValue(args, "--ram-keep-gib", rk);
        if (int.TryParse(TxtPort.Text.Trim(), out var port)) d["port"] = port;

        var wantVision = ChkVision.IsChecked == true && ModelHasVision();
        if (wantVision)
        {
            if (!HasFlag(args, "--vision"))
            {
                args.Add("--vision");
                EnsureVisionBlock(d);
            }
        }
        else
        {
            if (HasFlag(args, "--vision")) RemoveFlag(args, "--vision");
            d.Remove("vision");
        }
    }

    private void EnsureVisionBlock(JsonObject d)
    {
        if (d["vision"] is JsonObject) return;
        if (CmbModel.SelectedItem is not PickItem mi) return;
        var mo = ReadJsonObject(mi.FilePath);
        if (mo?["vision"] is not JsonObject mv) return;
        var vv = (JsonObject)mv.DeepClone();
        if (!vv.ContainsKey("gpu")) vv["gpu"] = false;
        if (!vv.ContainsKey("max_tokens")) vv["max_tokens"] = 512;
        if (!vv.ContainsKey("threads")) vv["threads"] = 16;
        d["vision"] = vv;
    }

    private bool ModelHasVision()
    {
        if (CmbModel.SelectedItem is not PickItem mi) return false;
        var mo = ReadJsonObject(mi.FilePath);
        return mo?["vision"] is JsonObject;
    }

    private JsonObject? BuildUpdatedProfile()
    {
        if (_profile is null) return null;
        var d = (JsonObject)JsonNode.Parse(_profile.ToJsonString())!;
        ApplyControlsToProfile(d);
        return d;
    }

    private void ApplyOverridesFromControls()
    {
        if (_updating || _profile is null) return;
        ApplyControlsToProfile(_profile);
        RefreshAllSummaries();
    }

    private void FillControlsFromProfile()
    {
        if (_profile is null) return;
        _updating = true;
        try
        {
            var map = ArgsMap(_profile["args"] as JsonArray);
            var ctx = map.GetValueOrDefault("--max-context") ?? "65536";
            SelectComboByPrefix(CmbContext, ctx, ctx.Length > 0 && ctx.All(char.IsDigit) ? $"{ctx} ({FmtCtx(ctx)})" : null);
            SelectComboByPrefix(CmbKv, map.GetValueOrDefault("--kv") ?? "k8v4", null);
            var hasVision = HasFlag(_profile["args"] as JsonArray, "--vision") && _profile["vision"] is JsonObject;
            ChkVision.IsEnabled = ModelHasVision();
            ChkVision.IsChecked = hasVision && ModelHasVision();
            TxtRamKeep.Text = map.TryGetValue("--ram-keep-gib", out var rk) && rk is not null ? rk : "0";
            TxtPort.Text = _profile["port"]?.ToString() ?? "8085";
            SelectComboByPrefix(CmbHost, _host, null);
            TxtApiKey.Text = _apiKey;
        }
        finally { _updating = false; }
    }

    private void SelectComboByPrefix(ComboBox cmb, string value, string? addContent)
    {
        foreach (var item in cmb.Items)
        {
            if (item is ComboBoxItem ci && ci.Content is string s)
            {
                var head = s.Split(' ')[0];
                if (head == value) { cmb.SelectedItem = ci; return; }
            }
        }
        if (!string.IsNullOrEmpty(value))
        {
            var ci = new ComboBoxItem { Content = addContent ?? value };
            cmb.Items.Add(ci);
            cmb.SelectedItem = ci;
        }
        else if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
    }

    private string ComboPrefix(ComboBox cmb)
    {
        if (cmb.SelectedItem is ComboBoxItem ci && ci.Content is string s)
            return s.Split(' ')[0];
        if (cmb.SelectedItem is string str) return str.Split(' ')[0];
        return "";
    }

    // ================= 摘要 / 预览 / 检查 =================

    private static string FmtCtx(string ctx)
    {
        if (int.TryParse(ctx, out var n) && n >= 1024 && n % 1024 == 0)
        {
            var k = n / 1024;
            if (k >= 1024 && k % 1024 == 0) return $"{k / 1024}M";
            return $"{k}K";
        }
        return ctx;
    }

    private static double KvGib(string ctx, string kv)
    {
        if (!int.TryParse(ctx, out var cells) || cells <= 0) return 0;
        double perCell = kv.Contains("q4", StringComparison.OrdinalIgnoreCase)
            ? 2.81 / 524288.0
            : 3.98 / 524288.0;
        return perCell * cells;
    }

    /// <summary>内存估算：arena 16.25 + KV + 视觉 1.0 + 余量 1.5 + 内存预留（--ram-keep-gib）。</summary>
    private static (double Kv, bool Vis, double RamKeep, double Need) MemoryBreakdown(JsonObject profile)
    {
        var args = profile["args"] as JsonArray;
        var map = ArgsMap(args);
        var kv = KvGib(map.GetValueOrDefault("--max-context") ?? "0", map.GetValueOrDefault("--kv") ?? "k8v4");
        var vis = HasFlag(args, "--vision");
        double ramKeep = 0;
        if (double.TryParse(map.GetValueOrDefault("--ram-keep-gib"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var rk)) ramKeep = rk;
        return (kv, vis, ramKeep, 16.25 + kv + (vis ? 1.0 : 0.0) + 1.5 + ramKeep);
    }

    private static double EstimateNeedGb(JsonObject profile) => MemoryBreakdown(profile).Need;

    /// <summary>档位显示名 + 该档位预估需要的可用内存，如「06 · 256K …　·　需 ≈20.7 GB」。</summary>
    private static string PresetLabelWithEstimate(string path)
    {
        var label = ReadLabel(path, "_preset_label");
        var obj = ReadJsonObject(path);
        if (obj is null) return label;
        try { return $"{label}　·　需 ≈{EstimateNeedGb(obj):F1} GB"; }
        catch { return label; }
    }

    private void RefreshAllSummaries()
    {
        UpdateSummary();
        UpdatePresetDetail();
        UpdatePreview();
        UpdateDirtyState();
        UpdateMemoryUI();
    }

    private void UpdateSummary()
    {
        SummaryChips.Children.Clear();
        if (_profile is null)
        {
            ConfigTitle.Text = "（未载入配置）";
            return;
        }
        var map = ArgsMap(_profile["args"] as JsonArray);
        var modelLabel = CmbModel.SelectedItem is PickItem mi ? mi.Label : (_profile["model_name"]?.ToString() ?? "-");
        var presetLabel = CmbPreset.SelectedItem is PickItem pi ? pi.Label : "自定义";
        if (CmbPreset.SelectedItem is PickItem pc && pc.IsCustom) presetLabel = "自定义覆盖";

        var ctx = map.GetValueOrDefault("--max-context") ?? "-";
        var kv = map.GetValueOrDefault("--kv") ?? "-";
        var vis = HasFlag(_profile["args"] as JsonArray, "--vision");
        var prefill = map.GetValueOrDefault("--prefill") ?? "-";
        var expert = map.GetValueOrDefault("--expert-cache") ?? "-";
        var rk = map.GetValueOrDefault("--ram-keep-gib") ?? "0";
        var port = _profile["port"]?.ToString() ?? "-";
        var draft = _profile["drafting"]?.ToString() ?? map.GetValueOrDefault("--draft") ?? "-";

        ConfigTitle.Text = $"{modelLabel} · {FmtCtx(ctx)} · {kv} · 视觉{(vis ? "开" : "关")}";
        var mem = MemoryBreakdown(_profile);
        var chips = new List<(string, string)>
        {
            ("模型", modelLabel),
            ("参数档位", presetLabel),
            ("上下文", $"{FmtCtx(ctx)}（{ctx}）"),
            ("KV 精度", kv),
            ("视觉", vis ? "开" : "关"),
            ("预填充", prefill),
            ("专家缓存", HasFlag(_profile["args"] as JsonArray, "--expert-cache-per-layer") ? $"{expert}（按层）" : expert),
            ("草稿", draft),
            ("内存预留", $"{rk} GiB"),
            ("预计需要内存", $"≈ {mem.Need:F1} GB"),
            ("端口", port),
            ("监听", _host)
        };
        foreach (var (label, value) in chips)
        {
            var border = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 8, 8)
            };
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B))
            });
            sp.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(value) ? "-" : value,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 320
            });
            border.Child = sp;
            SummaryChips.Children.Add(border);
        }
    }

    private void UpdatePresetDetail()
    {
        if (_profile is null) { PresetDetail.Text = ""; return; }
        var map = ArgsMap(_profile["args"] as JsonArray);
        var ctx = map.GetValueOrDefault("--max-context") ?? "0";
        var kv = map.GetValueOrDefault("--kv") ?? "-";
        var vis = HasFlag(_profile["args"] as JsonArray, "--vision");
        var kvGib = KvGib(ctx, kv);
        var need = 16.25 + kvGib + (vis ? 1.0 : 0.0) + 1.5;
        var rkText = map.GetValueOrDefault("--ram-keep-gib") ?? "0";
        var lines = new List<string>
        {
            $"上下文 {FmtCtx(ctx)}（{ctx}） · KV {kv} · 视觉 {(vis ? "开" : "关")} · 内存预留 {rkText} GiB",
            $"预填充 {map.GetValueOrDefault("--prefill") ?? "-"} · 专家缓存 {map.GetValueOrDefault("--expert-cache") ?? "-"}{(HasFlag(_profile["args"] as JsonArray, "--expert-cache-per-layer") ? "（按层）" : "")} · 草稿 {_profile["drafting"]?.ToString() ?? map.GetValueOrDefault("--draft") ?? "-"}",
            $"预计需要可用内存 ≈ {need:F1} GB（arena 16.25 + KV {kvGib:F2} + 视觉 {(vis ? 1.0 : 0.0):F1} + 余量 1.5 + 预留 {rkText}）"
        };
        PresetDetail.Text = string.Join("\n", lines);
    }

    private string LaunchCommand()
    {
        var port = int.TryParse(TxtPort.Text.Trim(), out var p) ? p.ToString() : "8085";
        var host = ComboPrefix(CmbHost);
        if (host.Length == 0) host = _host;
        var key = TxtApiKey.Text.Trim();
        return $"strata.py serve --profile \"{InstallCfg}\" --host {host} --port {port}" +
               (key.Length > 0 ? " --api-key ***" : "");
    }

    private void UpdatePreview()
    {
        if (_profile is null)
        {
            TxtPreview.Text = "（未载入配置）";
            return;
        }
        var updated = BuildUpdatedProfile() ?? _profile;
        TxtPreview.Text =
            "# 启动命令\n" + LaunchCommand() + "\n\n" +
            $"# 等效 profile（保存后写入母本：{MasterProfile}）\n" +
            updated.ToJsonString(Pretty);
    }

    private bool IsDirty()
    {
        if (_profile is null) return false;
        var cur = BuildUpdatedProfile();
        return cur is not null && Canonical(cur) != _savedCanon;
    }

    private void UpdateDirtyState()
    {
        var dirty = IsDirty();
        DirtyText.Text = dirty ? "● 未保存的修改" : "● 已保存";
        DirtyText.Foreground = new SolidColorBrush(dirty
            ? Color.FromRgb(0xD9, 0x77, 0x06)
            : Color.FromRgb(0x16, 0xA3, 0x4A));
        BottomHint.Text = dirty
            ? "有未保存的修改 —— 点击「保存配置」或「保存并重启」生效"
            : "已与母本一致";
    }

    private void UpdateMemoryUI()
    {
        GetMemory(out var totalGb, out var availGb);
        _availGb = availGb;
        var updated = BuildUpdatedProfile();
        if (updated is null)
        {
            MemText.Text = $"物理内存：可用 {availGb:F1} GB / 共 {totalGb:F1} GB";
            GpuText.Text = _gpuText;
            WarnBox.Visibility = Visibility.Collapsed;
            return;
        }
        var map = ArgsMap(updated["args"] as JsonArray);
        var ctx = map.GetValueOrDefault("--max-context") ?? "0";
        var kv = map.GetValueOrDefault("--kv") ?? "k8v4";
        var vis = HasFlag(updated["args"] as JsonArray, "--vision");
        var mem = MemoryBreakdown(updated);
        var kvGib = mem.Kv;
        var need = mem.Need;
        var rkPart = mem.RamKeep > 0 ? $" + 预留 {mem.RamKeep:F0}" : "";
        MemText.Text = $"物理内存：可用 {availGb:F1} GB / 共 {totalGb:F1} GB　·　本档预计需要 ≈ {need:F1} GB（arena 16.25 + KV {kvGib:F2} + 视觉 {(vis ? 1.0 : 0.0):F1} + 余量 1.5{rkPart}）";
        GpuText.Text = _gpuText;

        var warns = new List<string>();
        if (availGb < need)
            warns.Add($"可用内存不足：还差约 {(need - availGb):F1} GB。arena 需要 16.25 GiB 连续内存，不足时会退化成文件专家（速度从 ~90 掉到 ~16 tok/s）。建议关闭浏览器/WorkBuddy，或降低上下文/关闭视觉。");
        if (int.TryParse(ctx, out var c) && c >= 524288)
        {
            warns.Add(kv.Contains("q4", StringComparison.OrdinalIgnoreCase)
                ? "512K + q4_0：启动前请关闭浏览器，并确保可用内存 ≥ 24 GB。"
                : "512K + k8v4：KV 约 3.98 GiB，建议可用内存 ≥ 24 GB 且先关闭浏览器。");
        }
        if (warns.Count > 0)
        {
            CheckNote.Text = string.Join("\n\n", warns);
            WarnBox.Visibility = Visibility.Visible;
        }
        else
        {
            WarnBox.Visibility = Visibility.Collapsed;
        }
    }

    // ================= 事件：界面交互 =================

    private void OnOverrideChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updating) return;
        if (ReferenceEquals(sender, CmbHost)) _host = ComboPrefix(CmbHost);
        ApplyOverridesFromControls();
    }

    private void OnTextFieldChanged(object? sender, TextChangedEventArgs e)
    {
        if (_updating) return;
        _apiKey = TxtApiKey.Text.Trim();
        ApplyOverridesFromControls();
    }

    private void OnVisionClick(object? sender, RoutedEventArgs e)
    {
        if (_updating) return;
        if (ChkVision.IsChecked == true && !ModelHasVision())
        {
            ChkVision.IsChecked = false;
            Log("当前模型没有视觉权重，无法启用视觉");
            return;
        }
        ApplyOverridesFromControls();
    }

    private void OnResetOverridesClick(object? sender, RoutedEventArgs e)
    {
        if (CmbPreset.SelectedItem is PickItem pi && pi.IsCustom)
        {
            Log("当前是自定义配置，没有可恢复的档位默认值");
            return;
        }
        ComposeFromSelection();
        RefreshAllSummaries();
        Log("已恢复为所选档位的默认参数");
    }

    private void OnMainTabChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (MainTabs.SelectedIndex == 2) RefreshLogView();
    }

    // ================= 操作：保存 / 启停 =================

    private void OnSaveClick(object? sender, RoutedEventArgs e) => DoSave(restart: false);

    private void OnSaveRestartClick(object? sender, RoutedEventArgs e) => DoSave(restart: true);

    private bool DoSave(bool restart)
    {
        try
        {
            if (_profile is null) { Log("没有可保存的配置"); return false; }
            Directory.CreateDirectory(BackupDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var bak = Path.Combine(BackupDir, $"run-profile_{stamp}.json");
            if (File.Exists(MasterProfile)) File.Copy(MasterProfile, bak, overwrite: true);
            Log($"已备份 -> {bak}");

            var updated = BuildUpdatedProfile()!;
            var json = updated.ToJsonString(Pretty);
            File.WriteAllText(MasterProfile, json, new UTF8Encoding(false));
            _profile = updated;
            _savedCanon = Canonical(updated);
            SaveUiSettings();
            Log($"已保存母本: {MasterProfile}");
            RefreshAllSummaries();
            _ = RefreshStatusAsync();

            if (restart)
            {
                Log("正在重启服务...");
                StopService(waitMs: 6000);
                StartService();
            }
            else
            {
                Log("配置已保存。参数需重启服务后生效（可点「保存并重启」）");
            }
            return true;
        }
        catch (Exception ex)
        {
            Log($"保存失败: {ex.Message}");
            MessageBox.Show(this, ex.Message, "保存失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void OnStartClick(object? sender, RoutedEventArgs e) => StartService();

    private async void OnStopClick(object? sender, RoutedEventArgs e)
    {
        StopService(waitMs: 1500);
        await RefreshStatusAsync();
    }

    private void StartService()
    {
        try
        {
            if (!int.TryParse(TxtPort.Text.Trim(), out var port))
            {
                Log("端口无效，无法启动");
                return;
            }
            var host = ComboPrefix(CmbHost);
            if (host.Length == 0) host = _host.Length > 0 ? _host : "0.0.0.0";
            var key = TxtApiKey.Text.Trim();

            if (IsDirty())
            {
                var ans = MessageBox.Show(this,
                    "当前有未保存的修改，是否先保存再启动？",
                    "未保存修改", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (ans == MessageBoxResult.Cancel) return;
                if (ans == MessageBoxResult.Yes && !DoSave(restart: false)) return;
            }

            if (IsPortListening(port))
            {
                Log($"端口 {port} 已在监听，跳过启动（不叠加实例）");
                _ = RefreshStatusAsync();
                return;
            }

            var python = Path.Combine(StrataRoot, @"python\python.exe");
            var app = Path.Combine(StrataRoot, "strata.py");
            if (!File.Exists(python))
            {
                Log($"找不到 python 运行时: {python}");
                MessageBox.Show(this, $"找不到 python 运行时：\n{python}", "启动失败",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            if (!File.Exists(app)) { Log($"找不到 strata.py: {app}"); return; }
            if (!File.Exists(MasterProfile)) { Log($"找不到母本配置: {MasterProfile}"); return; }

            var installDir = Path.GetDirectoryName(InstallCfg);
            if (!string.IsNullOrEmpty(installDir)) Directory.CreateDirectory(installDir);
            File.Copy(MasterProfile, InstallCfg, overwrite: true);
            Log($"已同步配置 -> {InstallCfg}");

            var psi = new ProcessStartInfo(python)
            {
                WorkingDirectory = StrataRoot,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(app);
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("--profile");
            psi.ArgumentList.Add(InstallCfg);
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add(host);
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(port.ToString());
            if (key.Length > 0)
            {
                psi.ArgumentList.Add("--api-key");
                psi.ArgumentList.Add(key);
            }
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONNOUSERSITE"] = "1";
            foreach (var n in new[] { "HTTPS_PROXY", "https_proxy", "HTTP_PROXY", "http_proxy", "ALL_PROXY", "all_proxy" })
                psi.Environment.Remove(n);

            var proc = Process.Start(psi);
            if (proc is null) { Log("启动失败：Process.Start 返回空"); return; }

            _starting = true;
            _running = false;
            var gen = ++_runGen;
            SetStartingUi();
            UpdateButtons();
            Log($"已启动 python（PID={proc.Id}，host={host}, port={port}）");
            Log(@"引擎日志: logs\strata-serve.log");
            _ = WaitHealthyAsync(port, gen);
        }
        catch (Exception ex)
        {
            _starting = false;
            Log($"启动异常: {ex.GetType().Name}: {ex.Message}");
            MessageBox.Show(this, ex.Message, "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            UpdateButtons();
        }
    }

    private void SetStartingUi()
    {
        StatusDot.Fill = Brush(0xD9, 0x77, 0x06);
        StatusPillText.Text = "启动中";
        OverviewText.Text = "正在启动服务…";
        OverviewSub.Text = "加载模型与 arena（首次约 20–60 秒）…";
    }

    private void StopService(int waitMs)
    {
        _runGen++;
        _starting = false;
        _running = false;
        _wasRunning = false;
        _portBusy = false;
        UpdateButtons();
        try
        {
            var port = int.TryParse(TxtPort.Text.Trim(), out var p) ? p : 8085;
            KillByName("strata.exe");
            KillByName("strata-vision.exe");
            KillByName("strata-q4-lite.exe");
            KillPortOwner(port);
            Log($"已发送停止（端口 {port}）");
            if (waitMs > 0)
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < waitMs)
                {
                    if (Process.GetProcessesByName("strata").Length == 0 &&
                        Process.GetProcessesByName("strata-vision").Length == 0)
                        break;
                    Thread.Sleep(200);
                }
            }
        }
        catch (Exception ex) { Log($"停止时出错: {ex.Message}"); }
    }

    private void KillByName(string name)
    {
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(name)))
        {
            try { p.Kill(entireProcessTree: false); Log($"结束进程 {name} (PID {p.Id})"); }
            catch { }
        }
    }

    private void KillPortOwner(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi)!;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            foreach (var line in output.Split('\n'))
            {
                if (line.Contains($":{port}") && line.Contains("LISTENING"))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5 && int.TryParse(parts[^1], out var pid))
                    {
                        try { Process.GetProcessById(pid).Kill(); Log($"结束端口占用进程 PID {pid}"); }
                        catch { }
                    }
                }
            }
        }
        catch { }
    }

    private async Task WaitHealthyAsync(int port, int gen)
    {
        Log("等待服务就绪（冷启动约 30–60 秒，512K 档更久）...");
        long logStart = 0;
        try { if (File.Exists(EngineLog)) logStart = new FileInfo(EngineLog).Length; } catch { }
        for (int i = 0; i < 90; i++)
        {
            await Task.Delay(2000);
            if (gen != _runGen) return;
            if (await ProbeHealthAsync(port))
            {
                if (gen != _runGen) return;
                _starting = false;
                Log("服务已就绪");
                await RefreshStatusAsync();
                _ = RefreshGpuAsync();
                return;
            }
            if (gen != _runGen) return;
            if (_starting)
            {
                if (i >= 12 && Process.GetProcessesByName("strata").Length == 0 &&
                    Process.GetProcessesByName("strata-vision").Length == 0)
                {
                    _starting = false;
                    Log("未检测到引擎进程（可能启动失败或已退出），请查看「日志」页的引擎日志");
                    await RefreshStatusAsync();
                    return;
                }
                OverviewSub.Text = $"正在加载模型与 arena… 已等待 {(i + 1) * 2} 秒（{LoadHint(logStart)}）";
            }
        }
        if (gen != _runGen) return;
        _starting = false;
        Log("等待超时（180 秒）。请查看「日志」页的引擎日志或 logs\\strata-serve.log");
        await RefreshStatusAsync();
    }

    private async Task<bool> ProbeHealthAsync(int port)
    {
        try
        {
            var resp = await _http.GetStringAsync($"http://127.0.0.1:{port}/health");
            return resp.Contains("\"status\"") && resp.Contains("ok");
        }
        catch { return false; }
    }

    private async Task RefreshStatusAsync()
    {
        if (!int.TryParse(TxtPort.Text.Trim(), out var port)) port = 8085;
        try
        {
            var json = await _http.GetStringAsync($"http://127.0.0.1:{port}/health");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var status = root.TryGetProperty("status", out var s) ? s.GetString() : "?";
            if (status == "ok")
            {
                var images = root.TryGetProperty("images", out var im) && im.ValueKind == JsonValueKind.True;
                var ctx = root.TryGetProperty("max_context", out var mc) && mc.TryGetInt32(out var c) ? c : 0;
                var model = root.TryGetProperty("model", out var md) ? md.GetString() : "?";
                _running = true;
                _portBusy = true;
                _starting = false;
                StatusDot.Fill = Brush(0x16, 0xA3, 0x4A);
                StatusPillText.Text = "运行中";
                OverviewText.Text = $"运行中 · {model}";
                var arena = ArenaState();
                OverviewSub.Text = $"上下文 {ctx} · 视觉 {(images ? "开" : "关")} · {arena} · 端口 {port}";
                if (!_wasRunning)
                {
                    _wasRunning = true;
                    _ = RefreshGpuAsync();
                }
                UpdateButtons();
                return;
            }
        }
        catch { }

        _running = false;
        _wasRunning = false;
        _portBusy = IsPortListening(port);
        if (_starting)
        {
            StatusDot.Fill = Brush(0xD9, 0x77, 0x06);
            StatusPillText.Text = "启动中";
        }
        else if (_portBusy)
        {
            StatusDot.Fill = Brush(0xD9, 0x77, 0x06);
            StatusPillText.Text = "异常";
            OverviewText.Text = "端口已占用 · 服务未响应";
            OverviewSub.Text = $"端口 {port} 被其他进程占用，或服务异常；可点「停止服务」清理后重试";
        }
        else
        {
            StatusDot.Fill = Brush(0x94, 0xA3, 0xB8);
            StatusPillText.Text = "未运行";
            OverviewText.Text = "服务未运行";
            OverviewSub.Text = "选择模型与参数档位后，点击下方「启动服务」";
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (BtnStart is null) return;
        BtnStart.IsEnabled = !_starting && !_running;
        BtnStop.IsEnabled = _starting || _running || _portBusy;
        BtnSaveRestart.IsEnabled = !_starting;
    }

    private string LoadHint(long since)
    {
        try
        {
            if (!File.Exists(EngineLog)) return "引擎启动中";
            using var fs = new FileStream(EngineLog, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            if (len <= since) return "引擎启动中";
            long start = Math.Max(since, len - 262144);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[len - start];
            int n = fs.Read(buf, 0, buf.Length);
            var seg = Encoding.UTF8.GetString(buf, 0, n);
            if (seg.Contains("loaded 16.25 GiB")) return "arena 已加载，等待服务就绪";
            if (seg.Contains("engine started:")) return "arena 加载中";
            return "引擎启动中";
        }
        catch { return "加载中"; }
    }

    private string ArenaState()
    {
        try
        {
            var txt = ReadTail(EngineLog, 160 * 1024);
            var idx = txt.LastIndexOf("engine started:", StringComparison.Ordinal);
            if (idx < 0) return "arena 状态未知";
            var seg = txt.Substring(idx);
            if (seg.Contains("loaded 16.25 GiB")) return "arena 正常（16.25 GiB）";
            if (seg.Contains("resident RAM mode") || seg.Contains("FileExpertSource") ||
                seg.Contains("not enough RAM") || seg.Contains("needs 16.25"))
                return "arena 降级（专家读盘，速度会变慢）";
            return "arena 正在加载";
        }
        catch { return "arena 状态未知"; }
    }

    // ================= 日志 =================

    private void OnRefreshLogClick(object? sender, RoutedEventArgs e) => RefreshLogView();

    private void OnLogSourceChanged(object? sender, RoutedEventArgs e)
    {
        if (IsLoaded) RefreshLogView();
    }

    private void OnOpenLogDirClick(object? sender, RoutedEventArgs e) => OpenPath(LogDir, "日志目录");

    private void RefreshLogView()
    {
        if (TxtLogView is null) return;
        try
        {
            if (RdoEngineLog.IsChecked == true)
                TxtLogView.Text = ReadTail(EngineLog, 96 * 1024);
            else
                TxtLogView.Text = ReadTail(GuiLogFile, 64 * 1024);
            TxtLogView.ScrollToEnd();
        }
        catch (Exception ex) { TxtLogView.Text = $"读取日志失败: {ex.Message}"; }
    }

    private static string ReadTail(string path, int maxBytes)
    {
        if (!File.Exists(path)) return $"(日志文件不存在: {path})";
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - maxBytes);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[fs.Length - start];
            int n = fs.Read(buf, 0, buf.Length);
            var text = Encoding.UTF8.GetString(buf, 0, n);
            if (start > 0)
            {
                int nl = text.IndexOf('\n');
                if (nl >= 0) text = text[(nl + 1)..];
            }
            return text.TrimEnd();
        }
        catch (Exception ex) { return $"(读取失败: {ex.Message})"; }
    }

    // ================= 杂项操作 =================

    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        _ = RefreshStatusAsync();
        UpdateMemoryUI();
        _ = RefreshGpuAsync();
        if (MainTabs.SelectedIndex == 2) RefreshLogView();
    }

    private void OnMonitorClick(object? sender, RoutedEventArgs e)
    {
        var port = int.TryParse(TxtPort.Text.Trim(), out var p) ? p : 8085;
        var url = $"http://127.0.0.1:{port}/#monitor";
        OpenUrl(url);
    }

    private void OnCopyUrlClick(object? sender, RoutedEventArgs e)
    {
        var port = int.TryParse(TxtPort.Text.Trim(), out var p) ? p : 8085;
        var ip = GetLanIp() ?? "127.0.0.1";
        var url = $"http://{ip}:{port}/v1";
        try { Clipboard.SetText(url); Log($"已复制: {url}"); }
        catch { Log($"复制失败，地址是: {url}"); }
    }

    private void OnCopyJsonClick(object? sender, RoutedEventArgs e)
    {
        var d = BuildUpdatedProfile();
        if (d is null) return;
        try { Clipboard.SetText(d.ToJsonString(Pretty)); Log("已复制当前 profile JSON"); }
        catch (Exception ex) { Log($"复制失败: {ex.Message}"); }
    }

    private void OnCopyCmdClick(object? sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(LaunchCommand()); Log("已复制启动命令"); }
        catch (Exception ex) { Log($"复制失败: {ex.Message}"); }
    }

    private void OnOpenMasterClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("notepad.exe", $"\"{MasterProfile}\"") { UseShellExecute = true });
            Log($"已用记事本打开 {MasterProfile}");
        }
        catch (Exception ex) { Log($"打开失败: {ex.Message}"); }
    }

    private void OnOpenModelDirClick(object? sender, RoutedEventArgs e) => OpenPath(GuiDir, "配置目录");

    private void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); Log($"已打开 {url}"); }
        catch (Exception ex) { Log($"打开失败: {ex.Message}"); }
    }

    private void OpenPath(string path, string what)
    {
        try
        {
            if (!Directory.Exists(path)) { Log($"{what}不存在: {path}"); return; }
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            Log($"已打开{what}: {path}");
        }
        catch (Exception ex) { Log($"打开失败: {ex.Message}"); }
    }

    private void OnSaveAsPresetClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_profile is null) { Log("没有可保存的配置"); return; }
            var label = PromptText("另存为参数档", "请输入档位名称（显示在下拉菜单中）：",
                $"自定义档位 {DateTime.Now:MMdd_HHmm}");
            if (string.IsNullOrWhiteSpace(label)) return;

            Directory.CreateDirectory(PresetDir);
            var d = (JsonObject)JsonNode.Parse(_profile.ToJsonString())!;
            foreach (var k in ModelTopKeys) d.Remove(k);
            d.Remove("_model_label");
            d.Remove("_preset_label");

            var pargs = new JsonArray();
            foreach (var (flag, val) in ParseArgs(d["args"] as JsonArray))
            {
                if (ModelPathFlags.Contains(flag)) continue;
                pargs.Add(flag);
                if (val is not null) pargs.Add(val);
            }
            d["args"] = pargs;

            if (d["vision"] is JsonObject vv)
            {
                var kept = new JsonObject();
                foreach (var k in ParamVisionKeys)
                    if (vv.TryGetPropertyValue(k, out var x) && x is not null) kept[k] = x.DeepClone();
                if (kept.Count == 0) d.Remove("vision");
                else d["vision"] = kept;
            }
            d["_preset_label"] = label;

            var dlg = new SaveFileDialog
            {
                Title = "另存参数档（不含模型路径）",
                InitialDirectory = PresetDir,
                Filter = "参数档 (*.json)|*.json",
                FileName = $"my-preset-{DateTime.Now:MMdd_HHmm}.json"
            };
            if (dlg.ShowDialog(this) != true) return;

            File.WriteAllText(dlg.FileName, d.ToJsonString(Pretty), new UTF8Encoding(false));
            Log($"已另存参数档: {dlg.FileName}");
            ReloadPresetListSelect(dlg.FileName);
            RefreshAllSummaries();
        }
        catch (Exception ex) { Log($"另存失败: {ex.Message}"); }
    }

    private void ReloadPresetListSelect(string? filePath)
    {
        var keepPath = filePath;
        _updating = true;
        CmbPreset.Items.Clear();
        if (Directory.Exists(PresetDir))
        {
            foreach (var f in Directory.GetFiles(PresetDir, "*.json").OrderBy(f => f))
                CmbPreset.Items.Add(new PickItem { FilePath = f, Label = PresetLabelWithEstimate(f) });
        }
        int idx = 0;
        if (!string.IsNullOrEmpty(keepPath))
        {
            for (int i = 0; i < CmbPreset.Items.Count; i++)
                if (CmbPreset.Items[i] is PickItem pi &&
                    string.Equals(Norm(pi.FilePath), Norm(keepPath), StringComparison.OrdinalIgnoreCase))
                { idx = i; break; }
        }
        if (CmbPreset.Items.Count > 0) CmbPreset.SelectedIndex = idx;
        _updating = false;
    }

    private string? PromptText(string title, string prompt, string defaultValue)
    {
        var w = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = Brushes.White,
            FontFamily = FontFamily,
            ShowInTaskbar = false
        };
        var sp = new StackPanel { Margin = new Thickness(18) };
        sp.Children.Add(new TextBlock
        {
            Text = prompt,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var tb = new TextBox { Text = defaultValue };
        sp.Children.Add(tb);
        var bp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var ok = new Button
        {
            Content = "确定",
            Style = (Style)FindResource("BtnPrimary"),
            IsDefault = true,
            Margin = new Thickness(0)
        };
        var cancel = new Button
        {
            Content = "取消",
            Style = (Style)FindResource("BtnSecondary"),
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0)
        };
        ok.Click += (_, _) => { w.DialogResult = true; };
        cancel.Click += (_, _) => { w.DialogResult = false; };
        bp.Children.Add(cancel);
        bp.Children.Add(ok);
        sp.Children.Add(bp);
        w.Content = sp;
        w.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return w.ShowDialog() == true ? tb.Text.Trim() : null;
    }

    // ================= UI 设置 / 资源探测 =================

    private void LoadUiSettings()
    {
        try
        {
            if (!File.Exists(UiSettingsFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(UiSettingsFile, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.TryGetProperty("host", out var h) && h.GetString() is { Length: > 0 } hs) _host = hs;
            if (root.TryGetProperty("api_key", out var k) && k.GetString() is { } ks) _apiKey = ks;
        }
        catch { /* 设置损坏则用默认值 */ }
    }

    private void SaveUiSettings()
    {
        try
        {
            var obj = new JsonObject
            {
                ["host"] = _host,
                ["api_key"] = _apiKey
            };
            File.WriteAllText(UiSettingsFile, obj.ToJsonString(Pretty), new UTF8Encoding(false));
        }
        catch { /* 忽略 */ }
    }

    private async Task RefreshGpuAsync()
    {
        string text;
        try
        {
            var psi = new ProcessStartInfo("nvidia-smi",
                "--query-gpu=memory.used,memory.total --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) text = "显存：没有 nvidia-smi";
            else
            {
                var line = (await proc.StandardOutput.ReadLineAsync()) ?? "";
                proc.WaitForExit(2000);
                var parts = line.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 2 && int.TryParse(parts[0], out var used) && int.TryParse(parts[1], out var total))
                    text = $"显存：已用 {used} / {total} MiB（可用 {total - used} MiB）";
                else text = "显存：读取失败（nvidia-smi 输出异常）";
            }
        }
        catch { text = "显存：读取失败（未安装 nvidia-smi 或驱动不可用）"; }
        _gpuText = text;
        if (IsLoaded) GpuText.Text = _gpuText;
    }

    [StructLayout(LayoutKind.Sequential)]
    private class MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx lpBuffer);

    private static void GetMemory(out double totalGb, out double availGb)
    {
        totalGb = 0; availGb = 0;
        try
        {
            var m = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(m))
            {
                totalGb = m.ullTotalPhys / 1024.0 / 1024.0 / 1024.0;
                availGb = m.ullAvailPhys / 1024.0 / 1024.0 / 1024.0;
            }
        }
        catch { }
    }

    private static bool IsPortListening(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("netstat", "-ano")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi)!;
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3000);
            return output.Split('\n').Any(l => l.Contains($":{port}") && l.Contains("LISTENING"));
        }
        catch { return false; }
    }

    private static string? GetLanIp()
    {
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    {
                        var ip = addr.Address.ToString();
                        if (ip.StartsWith("192.168.") || ip.StartsWith("10.") || ip.StartsWith("172."))
                            return ip;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    // ================= 签名 / 规范化 JSON =================

    private static string ProfileSignature(JsonObject p)
    {
        var parts = new List<string>();
        foreach (var (flag, val) in ParseArgs(p["args"] as JsonArray))
        {
            if (ModelPathFlags.Contains(flag)) continue;
            parts.Add(val is not null ? $"{flag}={val}" : flag);
        }
        parts.Sort();
        var sb = new StringBuilder(string.Join("|", parts));
        foreach (var key in new[] { "drafting", "memory_guard", "engine_silence_s" })
        {
            p.TryGetPropertyValue(key, out var v);
            sb.Append('|').Append(key).Append('=').Append(v?.ToJsonString() ?? "");
        }
        if (p["env"] is JsonObject env)
            foreach (var k in env.Select(kv => kv.Key).OrderBy(x => x, StringComparer.Ordinal))
                sb.Append("|env:").Append(k).Append('=').Append(env[k]?.ToJsonString() ?? "");
        if (p["user_args"] is JsonArray ua)
            sb.Append("|ua:").Append(string.Join(",", ua.Select(x => x?.ToString() ?? "")));
        if (p["vision"] is JsonObject vv)
        {
            foreach (var k in ParamVisionKeys)
            {
                vv.TryGetPropertyValue(k, out var x);
                sb.Append("|vis:").Append(k).Append('=').Append(x?.ToJsonString() ?? "");
            }
        }
        return sb.ToString();
    }

    private static string LooseSignature(JsonObject p)
    {
        var parts = new List<string>();
        foreach (var (flag, val) in ParseArgs(p["args"] as JsonArray))
        {
            if (ModelPathFlags.Contains(flag)) continue;
            parts.Add(val is not null ? $"{flag}={val}" : flag);
        }
        parts.Sort();
        return string.Join("|", parts) + "|drafting=" + (p["drafting"]?.ToString() ?? "");
    }

    private static string Canonical(JsonNode? node)
    {
        var sb = new StringBuilder();
        WriteCanonical(node, sb);
        return sb.ToString();
    }

    private static void WriteCanonical(JsonNode? node, StringBuilder sb)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                break;
            case JsonObject obj:
                sb.Append('{');
                bool first = true;
                foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsonSerializer.Serialize(kv.Key)).Append(':');
                    WriteCanonical(kv.Value, sb);
                }
                sb.Append('}');
                break;
            case JsonArray arr:
                sb.Append('[');
                for (int i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteCanonical(arr[i], sb);
                }
                sb.Append(']');
                break;
            default:
                sb.Append(node.ToJsonString());
                break;
        }
    }

    // ================= 日志和通用 =================

    private static SolidColorBrush Brush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private void Log(string msg)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        if (TxtLogView is not null && RdoAppLog.IsChecked == true)
        {
            TxtLogView.AppendText(line + Environment.NewLine);
            TxtLogView.ScrollToEnd();
        }
        try
        {
            File.AppendAllText(GuiLogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}",
                new UTF8Encoding(true));
        }
        catch { /* 写失败不影响主流程 */ }
    }
}
