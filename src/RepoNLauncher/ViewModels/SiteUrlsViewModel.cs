using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RepoNLauncher.Models;
using RepoNLauncher.Services;

namespace RepoNLauncher.ViewModels;

/// <summary>A URL button in the Run tab: one the user saved for the project, or one the app printed.</summary>
public sealed record SiteUrl(string Url, bool IsSaved)
{
    public string RemoveToolTip => IsSaved ? "Remove this URL" : "Hide this URL. Show hidden brings it back.";
}

/// <summary>Stands for the Add URL button, after the last URL in the Run tab's list of them.</summary>
public sealed class AddSiteUrl;

/// <summary>The button that brings back the hidden ones of the addresses printed.</summary>
public sealed record HiddenSiteUrls(int Count)
{
    public string Label => $"Show {Count} hidden";
}

/// <summary>
/// A project's URL buttons: the ones saved for it, there whether it runs or not, then the addresses the run shown has
/// printed, without those the user hid or saved another URL in place of.
/// </summary>
public sealed partial class SiteUrlsViewModel : ObservableObject
{
    private readonly ProjectInfo _info;
    private readonly Action _changed;
    private ObservableCollection<string> _printed = new();
    // The one being edited; null while a new one is added.
    private SiteUrl? _editing;

    /// <param name="info">Where the saved and hidden URLs are kept.</param>
    /// <param name="changed">Called to save them.</param>
    public SiteUrlsViewModel(ProjectInfo info, Action changed)
    {
        _info = info;
        _changed = changed;
        Refresh();
    }

    public ObservableCollection<SiteUrl> Items { get; } = new();

    /// <summary>One while any of the addresses printed are hidden, else none: the button is an item of the list, there only when it's needed.</summary>
    public ObservableCollection<HiddenSiteUrls> Hidden { get; } = new();

    [ObservableProperty] private bool _isEditorOpen;
    [ObservableProperty] private string _editorText = string.Empty;
    [ObservableProperty] private string _editorError = string.Empty;

    partial void OnEditorTextChanged(string value) => EditorError = string.Empty;

    /// <summary>Follows the addresses another run prints.</summary>
    public void Follow(ObservableCollection<string> printed)
    {
        _printed.CollectionChanged -= Printed_CollectionChanged;
        _printed = printed;
        _printed.CollectionChanged += Printed_CollectionChanged;
        Refresh();
    }

    /// <summary>The site an address the app printed stands for: the URL saved in its place, itself, or null when it's hidden.</summary>
    public string? SiteFor(string printed)
    {
        if (Saved.Any(s => Same(s.Url, printed))) return printed;
        if (Saved.FirstOrDefault(s => Same(s.Replaces, printed)) is { } instead) return instead.Url;
        return IsHidden(printed) ? null : printed;
    }

    [RelayCommand]
    private void Add() => OpenEditor(null);

    [RelayCommand]
    private void Edit(SiteUrl url) => OpenEditor(url);

    private void OpenEditor(SiteUrl? url)
    {
        _editing = url;
        EditorText = url?.Url ?? string.Empty;
        EditorError = string.Empty;
        // Shown anew even when it's open for another one, which puts the focus in it.
        IsEditorOpen = false;
        IsEditorOpen = true;
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsEditorOpen = false;
        _editing = null;
    }

    [RelayCommand]
    private void SaveEdit()
    {
        // Only web addresses: Windows would open any other kind with whichever program takes it.
        if (AddressInput.AsAddress(EditorText.Trim()) is not { } url
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            EditorError = "Type a web address, such as localhost:3000 or http://localhost:3000/admin.";
            return;
        }

        var saved = Saved.ToList();
        var index = _editing is { IsSaved: true } edited ? saved.FindIndex(s => Same(s.Url, edited.Url)) : -1;
        var replaces = index >= 0 ? saved[index].Replaces : null;
        // The app prints it again on the next run, where the new one is to stand.
        if (replaces == null && _editing != null && IsPrinted(_editing.Url)) replaces = _editing.Url;
        if (Same(replaces, url)) replaces = null;

        var entry = new SavedUrl { Url = url, Replaces = replaces };
        if (index >= 0) saved[index] = entry;
        else saved.Add(entry);
        // It may have been saved already.
        saved.RemoveAll(s => s != entry && Same(s.Url, url));

        _info.SavedUrls = saved;
        _info.HiddenUrls?.RemoveAll(h => Same(h, url));
        CancelEdit();
        Changed();
    }

    [RelayCommand]
    private void Remove(SiteUrl url)
    {
        var hidden = _info.HiddenUrls ??= new List<string>();
        void Hide(string printed)
        {
            if (!IsHidden(printed)) hidden.Add(printed);
        }

        if (Saved.FirstOrDefault(s => Same(s.Url, url.Url)) is { } saved)
        {
            _info.SavedUrls!.Remove(saved);
            // The address it stood for doesn't come back in its place.
            if (saved.Replaces != null) Hide(saved.Replaces);
        }
        if (IsPrinted(url.Url)) Hide(url.Url);
        if (_editing == url) CancelEdit();
        Changed();
    }

    /// <summary>Brings back the addresses of the run shown that were hidden.</summary>
    [RelayCommand]
    private void ShowHidden()
    {
        _info.HiddenUrls?.RemoveAll(IsPrinted);
        Changed();
    }

    private IEnumerable<SavedUrl> Saved => _info.SavedUrls ?? Enumerable.Empty<SavedUrl>();

    private bool IsPrinted(string url) => _printed.Any(p => Same(p, url));

    private bool IsHidden(string url) => _info.HiddenUrls?.Any(h => Same(h, url)) == true;

    // http://localhost:3000 and http://localhost:3000/ are one page.
    private static bool Same(string? a, string? b) => a != null && b != null && a.TrimEnd('/') == b.TrimEnd('/');

    private void Changed()
    {
        if (_info.SavedUrls is { Count: 0 }) _info.SavedUrls = null;
        if (_info.HiddenUrls is { Count: 0 }) _info.HiddenUrls = null;
        _changed();
        Refresh();
    }

    private void Printed_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        var shown = Saved.Select(s => new SiteUrl(s.Url, true))
            .Concat(_printed.Where(p => !Saved.Any(s => Same(s.Url, p) || Same(s.Replaces, p)) && !IsHidden(p))
                .Select(p => new SiteUrl(p, false)))
            .ToList();

        // Only what changed, so a button being pressed isn't made anew as the app prints another address.
        for (var i = Items.Count - 1; i >= 0; i--)
            if (!shown.Contains(Items[i])) Items.RemoveAt(i);
        for (var i = 0; i < shown.Count; i++)
        {
            var at = Items.IndexOf(shown[i]);
            if (at < 0) Items.Insert(i, shown[i]);
            else if (at != i) Items.Move(at, i);
        }

        var hidden = new HiddenSiteUrls(_printed.Count(p => IsHidden(p) && !Saved.Any(s => Same(s.Url, p) || Same(s.Replaces, p))));
        if (Hidden.FirstOrDefault() == hidden) return;
        Hidden.Clear();
        if (hidden.Count > 0) Hidden.Add(hidden);
    }
}
