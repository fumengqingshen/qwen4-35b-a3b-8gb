using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace Qwen4Shell;

/// <summary>
/// 极简 WPF 外壳：不做推理、不做轮询，只负责参数拼装与启停。
/// 强制软件渲染，避免占用本就紧张的显存（本机显存余量约 1.3GB）。
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // 关键：关闭 WPF 的 DirectX 硬件加速，改用软件渲染。
        // 参数外壳只有表单和按钮，软件渲染完全够用，且把显存占用降到 0。
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        base.OnStartup(e);
    }
}
