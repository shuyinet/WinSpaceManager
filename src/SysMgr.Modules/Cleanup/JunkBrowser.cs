namespace SysMgr.Modules.Cleanup;

/// <summary>
/// 支持的浏览器（FR-CLEAN-02）。IE 已退役不支持。
/// 默认目录由 CleanupService 定义，自定义位置从已保存设置读取；rules\cleanup_targets.json 仅作参考。
/// </summary>
public enum JunkBrowser
{
    Edge,      // Microsoft Edge（Chromium 内核）
    Chrome,    // Google Chrome
    Firefox,   // Mozilla Firefox（数据存储结构与 Chromium 系不同，规则单独配置）
    Brave,     // Brave（Chromium 系）
    Opera,     // Opera（Chromium 系）
    Vivaldi    // Vivaldi（Chromium 系）；追加以保持既有配置数值兼容
}
