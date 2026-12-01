using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.UnitTests;

/// <summary>
/// Loads an assembly named <c>Polhem.JsonRpc.Payload.Server</c> 1.2.0.0 into the test process and checks a dispatcher
/// built with the public constructor, which finds the package among the loaded assemblies itself.
/// </summary>
/// <remarks>
/// While the assembly is loaded every dispatcher of the process refuses streaming methods, so these tests run alone, in
/// the collection of <see cref="CompiledVersionGuardProcessTests"/>, and unload it before they return.
/// </remarks>
[Collection(CompiledVersionGuardProcessTests.Name)]
public class OutdatedPayloadServerProcessTests
{
    private const string PackageName = "Polhem.JsonRpc.Payload.Server";

    [Fact(DisplayName = "Outdated payload package: a dispatcher refuses streaming methods while Polhem.JsonRpc.Payload.Server 1.2 is loaded in any context, and streams again once that context has unloaded")]
    public async Task DispatchStreamingAsync_PackageLoadedInCollectibleContext_RefusesUntilUnloaded()
    {
        var dispatcher = new JsonRpcDispatcher(new JsonRpcServerOptions { ObjectFactory = new TestObjectFactory() });
        Assert.Null(OutdatedPayloadServer.Loaded);

        var context = await LoadCheckAndUnloadAsync(dispatcher);
        for (var attempt = 0; (context.IsAlive || OutdatedPayloadServer.Loaded is not null) && attempt < 20; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        // A package still counted would leave every later streaming test of the run refused.
        Assert.False(context.IsAlive, "The assembly could not be unloaded.");
        Assert.Null(OutdatedPayloadServer.Loaded);
        Assert.True((await StreamAsync(dispatcher))!.IsSuccess);
    }

    // The context is held strongly until Unload, and kept out of the test method so that nothing on the test's stack
    // holds it, or the assembly, once it returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> LoadCheckAndUnloadAsync(JsonRpcDispatcher dispatcher)
    {
        var context = new AssemblyLoadContext(PackageName, isCollectible: true);
        try
        {
            using (var image = new MemoryStream(BuildPackageAssembly())) { context.LoadFromStream(image); }

            Assert.Equal($"{PackageName} 1.2.0.0", OutdatedPayloadServer.Loaded);
            Assert.Equal(JsonRpcErrorCodes.InternalError, (await StreamAsync(dispatcher))!.Error!.Code);
        }
        finally
        {
            context.Unload();
        }
        return new WeakReference(context);
    }

    private static Task<JsonRpcResponse?> StreamAsync(JsonRpcDispatcher dispatcher) => dispatcher.DispatchStreamingAsync(
        new JsonRpcRequest("Stream.Count", DispatcherFixture.Element("""{"count": 1, "tag": "outdated-package"}"""), JsonRpcId.FromNumber(1)),
        DispatcherFixture.Http(), new NullSink());

    // An empty library with the package's name and the version before 1.3.
    private static byte[] BuildPackageAssembly()
    {
        var metadata = new MetadataBuilder();
        metadata.AddAssembly(metadata.GetOrAddString(PackageName), new Version(1, 2, 0, 0), default, default, default,
            AssemblyHashAlgorithm.Sha1);
        metadata.AddModule(0, metadata.GetOrAddString(PackageName + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder())
            .Serialize(image);
        return image.ToArray();
    }

    private sealed class NullSink : IJsonRpcStreamSink
    {
        public ValueTask StartAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask WriteAsync(JsonRpcRequest notification, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
