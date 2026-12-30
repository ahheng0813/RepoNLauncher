using RepoNLauncher.Models;

namespace RepoNLauncher.Services.VirtualBle;

/// <summary>
/// A ready-made device that knows its protocol: it says what the bytes mean and answers by itself. The app comes with
/// none. Those in LocalSamples, which git ignores, are found by themselves and are only in debug builds.
/// </summary>
public abstract class BleSample
{
    private static readonly Type[] Types = typeof(BleSample).Assembly.GetTypes()
        .Where(t => t.IsSubclassOf(typeof(BleSample)) && !t.IsAbstract)
        .ToArray();

    /// <summary>A new one of each, as it is when it's switched on.</summary>
    public static IReadOnlyList<BleSample> CreateAll() =>
        Types.Select(t => (BleSample)Activator.CreateInstance(t)!).OrderBy(s => s.Name).ToList();

    public abstract string Name { get; }

    /// <summary>How the device is set up for it, without who can connect.</summary>
    public abstract VirtualBleProfile Profile();

    /// <summary>The characteristic its answers come on.</summary>
    public abstract Guid AnswersOn { get; }

    /// <summary>What the bytes say, in words.</summary>
    public abstract string Describe(byte[] data);

    /// <summary>The answer to what an app wrote, or null for none. Called on any thread.</summary>
    public abstract byte[]? Answer(byte[] written);

    /// <summary>What it sends every second, or null for nothing. Called on any thread.</summary>
    public virtual byte[]? Heartbeat() => null;

    /// <summary>These would bury the rest of the log, so it leaves them out until they're asked for.</summary>
    public virtual bool IsHeartbeat(byte[] data) => false;
}
