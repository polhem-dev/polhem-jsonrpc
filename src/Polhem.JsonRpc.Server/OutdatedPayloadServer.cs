using System.Reflection;
using System.Runtime.Loader;

namespace Polhem.JsonRpc.Server;

/// <summary>
/// Finds <c>Polhem.JsonRpc.Payload.Server</c> before 1.3, which knows nothing of the items of a streamed call: its filter
/// seals the result and leaves every item as the method wrote it, so an encrypted call would stream in plain text
/// (ADR-005, decision 7). The package ranges let it run under a later server.
/// </summary>
internal static class OutdatedPayloadServer
{
    private const string PayloadServerAssembly = "Polhem.JsonRpc.Payload.Server";

    // All four parts, so that 1.3.0.0 compares equal to it: Version(1, 3) leaves the build and revision undefined, below 0.
    private static readonly Version s_itemsSealedSince = new(1, 3, 0, 0);

    private static readonly Lock s_gate = new();

    // A match in a context that cannot unload stays for the process.
    private static string? s_permanent;

    // A match in a collectible context is held weakly, so that it neither keeps the context alive nor outlives it.
    private static readonly List<(WeakReference<Assembly> Assembly, string Name)> s_collectible = [];

    static OutdatedPayloadServer()
    {
        // Subscribed before the scan, so that an assembly loaded in between is not missed.
        AssemblyLoadEventHandler noteLoaded = (_, e) => Note(e.LoadedAssembly);
        AppDomain.CurrentDomain.AssemblyLoad += noteLoaded;
        // The handler would otherwise keep a collectible context that loaded this package from ever unloading.
        if (AssemblyLoadContext.GetLoadContext(typeof(OutdatedPayloadServer).Assembly) is { IsCollectible: true } own)
        {
            own.Unloading += _ => AppDomain.CurrentDomain.AssemblyLoad -= noteLoaded;
        }
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) { Note(assembly); }
    }

    /// <summary>
    /// Gets the name and version of such an assembly loaded in any context of the process, or <c>null</c>. It sees the
    /// package however the host calls its filter, wrapped in a filter of its own included; one in a collectible context
    /// counts until that context has unloaded.
    /// </summary>
    public static string? Loaded
    {
        get
        {
            if (Volatile.Read(ref s_permanent) is { } permanent) { return permanent; }
            lock (s_gate)
            {
                s_collectible.RemoveAll(entry => !entry.Assembly.TryGetTarget(out _));
                return s_collectible.Count > 0 ? s_collectible[0].Name : null;
            }
        }
    }

    /// <summary>Gets the name and version of the assembly of the first filter that comes from such a package, or <c>null</c>.</summary>
    /// <param name="filters">The filters of a dispatcher.</param>
    public static string? FindIn(IEnumerable<IJsonRpcFilter> filters) =>
        filters.Select(filter => Describe(filter.GetType().Assembly.GetName())).FirstOrDefault(found => found is not null);

    /// <summary>Gets the name and version of the assembly when it is such a package, or <c>null</c>.</summary>
    /// <param name="name">The name of an assembly.</param>
    internal static string? Describe(AssemblyName name) =>
        string.Equals(name.Name, PayloadServerAssembly, StringComparison.Ordinal) && name.Version is { } version && version < s_itemsSealedSince
            ? $"{name.Name} {name.Version}"
            : null;

    // The package is never a dynamic assembly; tests build dynamic ones under its name, which the process must not take
    // for it.
    private static void Note(Assembly assembly)
    {
        if (assembly.IsDynamic || Describe(assembly.GetName()) is not { } found) { return; }
        if (!assembly.IsCollectible)
        {
            Volatile.Write(ref s_permanent, found);
            return;
        }
        lock (s_gate) { s_collectible.Add((new WeakReference<Assembly>(assembly), found)); }
    }
}
