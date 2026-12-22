using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using SysMgr.Core.Operations;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace SysMgr.App;

public partial class App : Application
{
    // Keep the lease rooted until process termination, including background work during WPF shutdown.
    private static ApplicationInstanceLease? _instanceLease;
    private static ApplicationSessionLease? _sessionLease;
    /// <summary>已装配的 V1 服务集合（供 ViewModel 使用）。</summary>
    public SysMgrServices? Services { get; private set; }

    /// <summary>截图服务（需要在主窗口创建后装配，因为全局快捷键绑定主窗口句柄）。</summary>
    public Screenshot.ScreenshotService? Screenshots { get; set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            _sessionLease = ApplicationSessionLease.TryAcquire(@"Local\WinSpaceManager-" + identity.User!.Value);
            if (_sessionLease is null)
            {
                if (!TryActivateExistingWindow())
                    MessageBox.Show("当前用户会话中软件已在运行，请返回现有窗口继续操作。", "sysmgr", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            _instanceLease = ApplicationInstanceLease.TryAcquire(CompositionRoot.DataDirectory);
            if (_instanceLease is null)
            {
                if (!TryActivateExistingWindow())
                    MessageBox.Show("软件已在运行，请返回现有窗口继续操作。", "sysmgr", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            MessageBox.Show($"无法取得应用数据目录的使用权：{ex.Message}", "启动失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        // 深色科技安全风：电光青蓝全局强调色（WPF-UI 所有 accent 控件同步换色）
        ApplicationAccentColorManager.Apply(Color.FromRgb(0x18, 0xC0, 0xFF));

        base.OnStartup(e);
        Services = CompositionRoot.Build();
    }

    private static bool TryActivateExistingWindow()
    {
        var id = ApplicationInstanceLease.ReadOwnerProcessId(CompositionRoot.DataDirectory);
        if (id is null) return false;
        try
        {
            using var process = Process.GetProcessById(id.Value);
            var window = process.MainWindowHandle;
            if (window == IntPtr.Zero) return false;
            if (IsIconic(window)) ShowWindow(window, 9);
            return SetForegroundWindow(window);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);
}
