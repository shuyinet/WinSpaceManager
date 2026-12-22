using SysMgr.App.Views;

namespace SysMgr.App.ViewModels.Navigation;

/// <summary>
/// NavigationView 页面工厂（WPF-UI 4.x IServiceProvider 模式）。
/// 按类型延迟创建并缓存页面，返回页面时保留扫描结果、筛选和进行中的操作。
/// </summary>
public sealed class PageProvider : IServiceProvider
{
    private readonly SysMgrServices _services;
    private readonly Dictionary<Type, object> _pages = new();

    public PageProvider(SysMgrServices services) => _services = services;

    public object? GetService(Type serviceType)
    {
        if (_pages.TryGetValue(serviceType, out var existing)) return existing;
        var page = CreatePage(serviceType);
        if (page is not null) _pages.Add(serviceType, page);
        return page;
    }

    private object? CreatePage(Type serviceType)
    {
        if (serviceType == typeof(DashboardPage)) return new DashboardPage(_services);
        if (serviceType == typeof(UninstallPage)) return new UninstallPage(_services);
        if (serviceType == typeof(ResidualPage)) return new ResidualPage(_services);
        if (serviceType == typeof(CSlimPage)) return new CSlimPage(_services);
        if (serviceType == typeof(CleanupPage)) return new CleanupPage(_services);
        if (serviceType == typeof(MigrationPage)) return new MigrationPage(_services);
        if (serviceType == typeof(SoftwareMovePage)) return new SoftwareMovePage(_services);
        if (serviceType == typeof(ScreenshotPage)) return new ScreenshotPage();
        if (serviceType == typeof(VisualizationPage)) return new VisualizationPage(_services);
        if (serviceType == typeof(StartupPage)) return new StartupPage(_services);
        if (serviceType == typeof(ShredPage)) return new ShredPage(_services);
        if (serviceType == typeof(LiveStreamPage)) return new LiveStreamPage(_services);
        if (serviceType == typeof(HistoryPage)) return new HistoryPage(_services);
        if (serviceType == typeof(SettingsPage)) return new SettingsPage(_services);
        return null;
    }
}
