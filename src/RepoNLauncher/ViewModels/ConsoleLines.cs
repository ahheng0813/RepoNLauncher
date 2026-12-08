using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace RepoNLauncher.ViewModels;

/// <summary>
/// A console's lines that come and go many at a time, as a log's do: a batch added at the end and the oldest let go from
/// the top, each as one change rather than one per line. Only for the <see cref="Controls.RunConsole"/>, which takes
/// changes of many lines; a list control bound to it would refuse them.
/// </summary>
public sealed class ConsoleLines : ObservableCollection<string>
{
    public void AddRange(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return;
        CheckReentrancy();
        var start = Count;
        foreach (var line in lines) Items.Add(line);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, lines.ToList(), start));
    }

    /// <summary>Lets go of the oldest lines.</summary>
    public void RemoveFirst(int count)
    {
        count = Math.Min(count, Count);
        if (count <= 0) return;
        if (count == Count)
        {
            Clear();
            return;
        }
        CheckReentrancy();
        var removed = new List<string>(count);
        for (var i = 0; i < count; i++) removed.Add(Items[i]);
        ((List<string>)Items).RemoveRange(0, count);
        Changed(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, 0));
    }

    private void Changed(NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(e);
    }
}
