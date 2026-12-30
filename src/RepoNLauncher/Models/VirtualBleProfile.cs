namespace RepoNLauncher.Models;

/// <summary>A characteristic of the virtual Bluetooth device, as it's set up in its window.</summary>
public class VirtualBleCharacteristic
{
    /// <summary>The service it's in: 4 hex digits (180F), or a whole UUID.</summary>
    public string Service { get; set; } = "";
    public string Uuid { get; set; } = "";
    public bool CanRead { get; set; }
    public bool CanWrite { get; set; }
    public bool CanWriteWithoutResponse { get; set; }
    public bool CanNotify { get; set; }

    /// <summary>What a read gets until something is written to it, in hex.</summary>
    public string Value { get; set; } = "";
}

/// <summary>What the virtual device answers by itself: these bytes written get that notification.</summary>
public class VirtualBleReply
{
    /// <summary>The bytes a write starts with, in hex; ?? is any byte.</summary>
    public string When { get; set; } = "";

    /// <summary>The characteristic that notifies.</summary>
    public string Characteristic { get; set; } = "";
    public string Reply { get; set; } = "";
}

/// <summary>A virtual Bluetooth device, as it's set up in its window.</summary>
public class VirtualBleProfile
{
    /// <summary>Tells it from another device set up the same; its Bluetooth address comes from it.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>What apps see when they scan. Another one makes it another device to them.</summary>
    public string Name { get; set; } = "Virtual device";

    /// <summary>What the window calls it instead of <see cref="Name"/>, if anything. Apps never see it.</summary>
    public string Nickname { get; set; } = "";

    /// <summary>The ready-made device that answers besides <see cref="Replies"/>, by its name; null for none.</summary>
    public string? Sample { get; set; }

    public List<VirtualBleCharacteristic> Characteristics { get; set; } = new();
    public List<VirtualBleReply> Replies { get; set; } = new();

    public bool ForAndroidStudioEmulators { get; set; } = true;
    public bool ForOtherEmulators { get; set; } = true;

    /// <summary>Off at first: this one is on the air, for every phone nearby to see.</summary>
    public bool ForPhones { get; set; }
}
