using System.Reflection;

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

    private static string? s_loaded;

    static OutdatedPayloadServer()
    {
        // Subscribed before the scan, so that an assembly loaded in between is not missed.
        AppDomain.CurrentDomain.AssemblyLoad += (_, e) => Note(e.LoadedAssembly);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) { Note(assembly); }
    }

    /// <summary>
    /// Gets the name and version of such an assembly loaded in the process, or <c>null</c>. It sees the package however
    /// the host calls its filter, wrapped in a filter of its own included.
    /// </summary>
    public static string? Loaded => Volatile.Read(ref s_loaded);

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
        if (assembly.IsDynamic) { return; }
        if (Describe(assembly.GetName()) is { } found) { Volatile.Write(ref s_loaded, found); }
    }
}
