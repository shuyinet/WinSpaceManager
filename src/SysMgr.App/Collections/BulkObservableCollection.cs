using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace SysMgr.App.Collections;

/// <summary>完整结果替换时只发出一次 Reset，避免视图逐条重新排序。</summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        // 先读取，支持来自当前集合的查询，并在枚举失败时保留原结果。
        var replacement = values.ToArray();
        CheckReentrancy();
        Items.Clear();
        foreach (var value in replacement) Items.Add(value);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
