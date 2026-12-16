using System.Windows.Input;
using DuplicateVideoCleaner.Mvvm;

namespace DuplicateVideoCleaner.ViewModels;

internal enum DialogTone { Neutral, Success, Caution, Critical }

internal sealed record DialogFact(string Label, string Value, string? Detail = null);

// A row in a dialog list: short text, with the full value as tooltip and accessible name.
internal sealed record DialogListItem(string Text, string Full);

// An in-window content dialog. The close (Cancel) button is the default and gets focus, so
// Enter and Esc never confirm a destructive action.
internal sealed class DialogViewModel : ObservableObject
{
    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal DialogViewModel(string title, string message, string closeText = "Close", string? primaryText = null,
        bool primaryIsDestructive = false)
    {
        Title = title;
        Message = message;
        CloseText = closeText;
        PrimaryText = primaryText;
        PrimaryIsDestructive = primaryIsDestructive;
        PrimaryCommand = new RelayCommand(() => Complete(true), () => Acknowledgement is null || IsAcknowledged);
        CloseCommand = new RelayCommand(() => Complete(false));
    }

    private bool _isAcknowledged;

    // When set, the primary action stays disabled until the user ticks this statement.
    public string? Acknowledgement { get; init; }
    public bool HasAcknowledgement => Acknowledgement is not null;
    public bool IsAcknowledged
    {
        get => _isAcknowledged;
        set
        {
            if (!Set(ref _isAcknowledged, value)) return;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string Title { get; }
    public string Message { get; }
    public string CloseText { get; }
    public string? PrimaryText { get; }
    public bool HasPrimary => PrimaryText is not null;
    public bool PrimaryIsDestructive { get; }
    public IReadOnlyList<DialogFact> Facts { get; init; } = [];
    public string? Warning { get; init; }
    public DialogTone WarningTone { get; init; } = DialogTone.Caution;
    public string? ListHeading { get; init; }
    public IReadOnlyList<DialogListItem> ListItems { get; init; } = [];
    public string? ListAutomationName { get; init; }
    public ICommand PrimaryCommand { get; }
    public ICommand CloseCommand { get; }
    public bool IsCompleted => _result.Task.IsCompleted;

    internal Task<bool> Result => _result.Task;

    internal void Complete(bool confirmed) => _result.TrySetResult(confirmed);
}

// A read-only list whose items are created when read, so a virtualised list of 100,000 rows only
// creates the rows on screen. Implements IList so WPF indexes it instead of copying it.
internal sealed class ProjectedList<TSource, T>(IReadOnlyList<TSource> source, Func<TSource, T> project) : IReadOnlyList<T>, System.Collections.IList
{
    public T this[int index] => project(source[index]);
    public int Count => source.Count;
    public IEnumerator<T> GetEnumerator() { for (var index = 0; index < source.Count; index++) yield return project(source[index]); }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

    object? System.Collections.IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
    bool System.Collections.IList.IsReadOnly => true;
    bool System.Collections.IList.IsFixedSize => true;
    bool System.Collections.ICollection.IsSynchronized => false;
    object System.Collections.ICollection.SyncRoot => this;
    int System.Collections.IList.Add(object? value) => throw new NotSupportedException();
    void System.Collections.IList.Clear() => throw new NotSupportedException();
    void System.Collections.IList.Insert(int index, object? value) => throw new NotSupportedException();
    void System.Collections.IList.Remove(object? value) => throw new NotSupportedException();
    void System.Collections.IList.RemoveAt(int index) => throw new NotSupportedException();
    // Records compare by value, so a projected item is found by an equal projection.
    bool System.Collections.IList.Contains(object? value) => ((System.Collections.IList)this).IndexOf(value) >= 0;
    int System.Collections.IList.IndexOf(object? value)
    {
        for (var index = 0; index < source.Count; index++)
            if (Equals(this[index], value)) return index;
        return -1;
    }
    void System.Collections.ICollection.CopyTo(Array array, int index)
    {
        for (var item = 0; item < source.Count; item++) array.SetValue(this[item], index + item);
    }
}

internal interface IFolderPicker
{
    string? PickFolder(string title, string? initialFolder);
}

internal interface IShellLauncher
{
    void Open(string path);
}
