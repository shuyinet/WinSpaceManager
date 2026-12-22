using System.Globalization;
using System.Windows.Data;
using SysMgr.Core.Rollback;

namespace SysMgr.App.Converters;

public sealed class RollbackStatusConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Format(value);

    public static string Format(object? value) => value switch
    {
        SnapshotStatus.Active => "未提交，需检查",
        SnapshotStatus.Committed => "执行已提交",
        SnapshotStatus.RolledBack => "已恢复",
        SnapshotStatus.RolledBackWithLimitations => "恢复流程结束，含无备份步骤",
        SnapshotStatus.FailedNeedsManual => "恢复失败，需人工检查",
        RollbackStrategy.PathRecordOnly => "仅记录，无备份",
        RollbackStrategy.Copy => "有恢复数据",
        _ => value?.ToString() ?? string.Empty
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
