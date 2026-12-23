using System.Globalization;
using System.Windows.Data;
using SysMgr.Modules.CSlim;

namespace SysMgr.App.Converters;

public sealed class CDriveCategoryConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        CDriveCategory.SystemReserved => "系统与保留空间",
        CDriveCategory.InstalledApps => "已安装软件（估算）",
        CDriveCategory.UserFiles => "用户文件",
        CDriveCategory.TempFiles => "临时文件与缓存",
        _ => "其他"
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => System.Windows.Data.Binding.DoNothing;
}
