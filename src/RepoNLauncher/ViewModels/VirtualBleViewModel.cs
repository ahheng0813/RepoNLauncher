using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RepoNLauncher.Models;
using RepoNLauncher.Services;

namespace RepoNLauncher.ViewModels;

/// <summary>
/// The virtual Bluetooth devices' window: the devices that are saved, any number of which run at the same time until
/// they're stopped or the window closes.
/// </summary>
public sealed partial class VirtualBleViewModel : ObservableObject
{
    private readonly IEmulatorService _emulators;
    private readonly Action<List<VirtualBleProfile>> _save;
    private string _saved;

    public VirtualBleViewModel(IEmulatorService emulators, IEnumerable<VirtualBleProfile> saved, Action<List<VirtualBleProfile>> save)
    {
        _emulators = emulators;
        _save = save;
        foreach (var profile in saved) Add(profile);
        _saved = JsonSerializer.Serialize(Profiles());
        Selected = Devices.FirstOrDefault();
    }

    public ObservableCollection<VirtualBleDeviceViewModel> Devices { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDevices))]
    [NotifyCanExecuteChangedFor(nameof(DuplicateCommand), nameof(RemoveCommand))]
    private VirtualBleDeviceViewModel? _selected;

    public bool HasDevices => Devices.Count > 0;
    private bool HasSelected => Selected != null;

    partial void OnSelectedChanged(VirtualBleDeviceViewModel? oldValue, VirtualBleDeviceViewModel? newValue)
    {
        if (oldValue != null) oldValue.IsSelected = false;
        if (newValue != null) newValue.IsSelected = true;
    }

    private List<VirtualBleProfile> Profiles() => Devices.Select(d => d.Profile()).ToList();

    /// <summary>Keeps the devices as they're set up now, if anything has changed.</summary>
    public void Save()
    {
        var profiles = Profiles();
        var json = JsonSerializer.Serialize(profiles);
        if (json == _saved) return;
        _saved = json;
        _save(profiles);
    }

    private VirtualBleDeviceViewModel Add(VirtualBleProfile profile)
    {
        var device = new VirtualBleDeviceViewModel(this, _emulators, profile);
        Devices.Add(device);
        return device;
    }

    /// <summary>The name, or when another device has it, the next number: Pump01 gives Pump02, and Pump gives Pump 2.</summary>
    public string FreeName(string name, VirtualBleDeviceViewModel? except = null) =>
        NextFree(name, Devices.Where(d => d != except).Select(d => d.Name.Trim()).ToHashSet());

    private static string NextFree(string name, HashSet<string> taken)
    {
        while (taken.Contains(name))
        {
            var digits = TrailingNumber().Match(name).Value;
            name = digits.Length == 0
                ? $"{name} 2"
                : name[..^digits.Length] + (int.Parse(digits) + 1).ToString().PadLeft(digits.Length, '0');
        }
        return name;
    }

    // As many digits as an int always has room for.
    [GeneratedRegex(@"[0-9]{1,8}$")]
    private static partial Regex TrailingNumber();

    [RelayCommand]
    private void AddDevice()
    {
        var profile = new VirtualBleProfile();
        profile.Name = FreeName(profile.Name);
        Selected = Add(profile);
        Save();
    }

    [RelayCommand(CanExecute = nameof(HasSelected))]
    private void Duplicate()
    {
        var profile = Selected!.Profile();
        profile.Id = new VirtualBleProfile().Id;
        profile.Name = FreeName(profile.Name);
        if (Selected.HasNickname) profile.Nickname = NextFree(Selected.DisplayName, Devices.Select(d => d.DisplayName.Trim()).ToHashSet());
        Selected = Add(profile);
        Save();
    }

    [RelayCommand(CanExecute = nameof(HasSelected))]
    private void Remove()
    {
        var device = Selected!;
        // One that was only just added has nothing to lose.
        if ((device.Characteristics.Count > 0 || device.IsRunning) && System.Windows.MessageBox.Show(
                $"Remove “{device.DisplayName}”? {(device.IsRunning ? "It stops, and its" : "Its")} set-up and log are gone for good.",
                "Remove virtual device", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question) != System.Windows.MessageBoxResult.OK) return;

        if (device.StopCommand.CanExecute(null)) device.StopCommand.Execute(null);
        var index = Devices.IndexOf(device);
        Devices.Remove(device);
        Selected = Devices.ElementAtOrDefault(Math.Min(index, Devices.Count - 1));
        Save();
    }

    [RelayCommand]
    private void StartAll()
    {
        foreach (var device in Devices.Where(d => d.StartCommand.CanExecute(null))) device.Start();
    }

    [RelayCommand]
    private void StopAll()
    {
        foreach (var device in Devices.Where(d => d.StopCommand.CanExecute(null))) device.StopCommand.Execute(null);
    }

    /// <summary>The window has closed: the devices stop with it, and how they're set up is kept.</summary>
    public void Close()
    {
        Save();
        StopAll();
    }
}
