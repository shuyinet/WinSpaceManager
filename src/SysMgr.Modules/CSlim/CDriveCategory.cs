namespace SysMgr.Modules.CSlim;

/// <summary>
/// C 盘占用分类（FR-CSLIM-01）。
/// </summary>
public enum CDriveCategory
{
    SystemReserved,   // 系统/保留空间（Windows 目录、系统保留分区、pagefile/hiberfil/swapfile）
    InstalledApps,    // 已确认安装卷的软件注册估算；不代表可直接释放空间
    UserFiles,        // 用户文件（用户 profile 中文档/桌面/下载/媒体等非缓存部分）
    TempFiles,        // 临时文件（空间分析服务计量的临时/缓存目录汇总）
    Other             // 其他（未归入上述分类的剩余占用，兜底项）
}
