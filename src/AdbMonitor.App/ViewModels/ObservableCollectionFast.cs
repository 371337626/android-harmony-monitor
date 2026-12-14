using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace AdbMonitor.App.ViewModels;

/// <summary>支持整组替换的 ObservableCollection（在 UI 线程内调用，事件按需触发）。</summary>
public sealed class ObservableCollectionFast<T> : ObservableCollection<T>
{
    public void Sync(IEnumerable<T> items)
    {
        var list = items.ToList();
        int i = 0;
        for (; i < list.Count; i++)
        {
            if (i < Count)
            {
                if (!EqualityComparer<T>.Default.Equals(this[i], list[i]))
                    this[i] = list[i];
            }
            else
            {
                Add(list[i]);
            }
        }
        while (Count > list.Count) RemoveAt(Count - 1);
    }
}
