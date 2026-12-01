using System.Reflection;
using System.Reflection.Emit;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.UnitTests;

public partial class DispatcherTests
{
    // A filter that only calls the next one, defined in an assembly of the given name and version. It stands for the
    // filter of an earlier Polhem.JsonRpc.Payload.Server, which the dispatcher can only tell by its assembly.
    private static IJsonRpcFilter PassThroughFilterFrom(string assemblyName, string version)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName(assemblyName) { Version = Version.Parse(version) }, AssemblyBuilderAccess.RunAndCollect);
        var type = assembly.DefineDynamicModule(assemblyName)
            .DefineType("PassThroughFilter", TypeAttributes.Public | TypeAttributes.Sealed, typeof(object), [typeof(IJsonRpcFilter)]);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        var invoke = typeof(IJsonRpcFilter).GetMethod(nameof(IJsonRpcFilter.InvokeAsync))!;
        var method = type.DefineMethod(invoke.Name,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            invoke.ReturnType, [.. invoke.GetParameters().Select(parameter => parameter.ParameterType)]);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(JsonRpcFilterDelegate).GetMethod(nameof(JsonRpcFilterDelegate.Invoke))!);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(method, invoke);
        return (IJsonRpcFilter)Activator.CreateInstance(type.CreateType())!;
    }

    [Theory(DisplayName = "While a filter of Polhem.JsonRpc.Payload.Server before 1.3 runs, a streaming method is refused with -32603 before it runs; other methods are not affected")]
    [InlineData("1.1.1.0")]
    [InlineData("1.2.0.0")]
    public async Task DispatchStreamingAsync_PayloadFilterBefore13_RefusesStreamingMethod(string version)
    {
        var dispatcher = DispatcherFixture.Create(o => o.Filters.Add(PassThroughFilterFrom("Polhem.JsonRpc.Payload.Server", version)));
        var tag = NewTag();
        var sink = new RecordingSink();

        var streamed = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 1, "tag": "{{tag}}"}"""), DispatcherFixture.Http(), sink);
        var ordinary = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Subtract", """{"minuend": 5, "subtrahend": 3}"""), DispatcherFixture.Http(), new RecordingSink());

        Assert.Equal(JsonRpcErrorCodes.InternalError, streamed!.Error!.Code);
        Assert.DoesNotContain(tag, StreamTarget.Ran);
        Assert.Empty(sink.Log);
        Assert.Equal(2, ordinary!.Result!.Value.GetProperty("difference").GetInt32());
    }

    private static JsonRpcDispatcher DispatcherWithLoadedPackage(Func<string?> findOutdatedPayloadServer, Action<JsonRpcServerOptions>? configure = null)
    {
        var options = new JsonRpcServerOptions { ObjectFactory = new TestObjectFactory() };
        configure?.Invoke(options);
        return new JsonRpcDispatcher(options, options.ObjectFactory, () => [], findOutdatedPayloadServer);
    }

    [Fact(DisplayName = "While Polhem.JsonRpc.Payload.Server before 1.3 is loaded, a streaming method is refused before any filter runs, even when a host's own filter wraps the payload filter")]
    public async Task DispatchStreamingAsync_PayloadServerBefore13Loaded_RefusesStreamingMethod()
    {
        var seen = new List<Type?>();
        var dispatcher = DispatcherWithLoadedPackage(() => "Polhem.JsonRpc.Payload.Server 1.2.0.0",
            o => o.Filters.Add(new ItemTypeRecordingFilter(seen)));
        var tag = NewTag();
        var sink = new RecordingSink();

        var streamed = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 1, "tag": "{{tag}}"}"""), DispatcherFixture.Http(), sink);
        // Refused before any filter once the package is known to be loaded, so a payload filter does not decrypt the call.
        Assert.Empty(seen);
        var ordinary = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Subtract", """{"minuend": 5, "subtrahend": 3}"""), DispatcherFixture.Http(), new RecordingSink());

        Assert.Equal(JsonRpcErrorCodes.InternalError, streamed!.Error!.Code);
        Assert.DoesNotContain(tag, StreamTarget.Ran);
        Assert.Empty(sink.Log);
        Assert.Equal(2, ordinary!.Result!.Value.GetProperty("difference").GetInt32());
    }

    [Fact(DisplayName = "A Polhem.JsonRpc.Payload.Server before 1.3 that a filter loads during the call is caught before the streaming method runs")]
    public async Task DispatchStreamingAsync_PayloadServerLoadedByFilter_RefusesBeforeMethodRuns()
    {
        var loaded = false;
        var dispatcher = DispatcherWithLoadedPackage(
            () => loaded ? "Polhem.JsonRpc.Payload.Server 1.2.0.0" : null,
            o => o.Filters.Add(new LoadingFilter(() => loaded = true)));
        var tag = NewTag();
        var sink = new RecordingSink();

        var response = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 1, "tag": "{{tag}}"}"""), DispatcherFixture.Http(), sink);

        Assert.Equal(JsonRpcErrorCodes.InternalError, response!.Error!.Code);
        Assert.DoesNotContain(tag, StreamTarget.Ran);
        Assert.Empty(sink.Log);
    }

    [Fact(DisplayName = "A dynamic assembly named Polhem.JsonRpc.Payload.Server is not taken for the package loaded in the process")]
    public void Loaded_DynamicAssemblyOfPackageName_IsIgnored()
    {
        _ = PassThroughFilterFrom("Polhem.JsonRpc.Payload.Server", "1.2.0.0");

        Assert.Null(OutdatedPayloadServer.Loaded);
    }

    // Stands for a filter of the host that loads the payload package when it first runs.
    private sealed class LoadingFilter(Action load) : IJsonRpcFilter
    {
        public ValueTask InvokeAsync(JsonRpcRequestContext context, JsonRpcFilterDelegate next)
        {
            load();
            return next(context);
        }
    }

    [Theory(DisplayName = "A filter of Polhem.JsonRpc.Payload.Server 1.3 or later, or of another assembly, leaves streaming methods alone")]
    [InlineData("Polhem.JsonRpc.Payload.Server", "1.3.0.0")]
    [InlineData("Polhem.JsonRpc.Payload.Server", "2.0.0.0")]
    [InlineData("Polhem.JsonRpc.Payload.ServerExtras", "1.0.0.0")]
    public async Task DispatchStreamingAsync_OtherFilterAssembly_RunsStreamingMethod(string assemblyName, string version)
    {
        var dispatcher = DispatcherFixture.Create(o => o.Filters.Add(PassThroughFilterFrom(assemblyName, version)));

        var response = await dispatcher.DispatchStreamingAsync(
            StreamRequest("Stream.Count", $$"""{"count": 2, "tag": "{{NewTag()}}"}"""), DispatcherFixture.Http(), new RecordingSink());

        Assert.Equal(2, response!.Result!.Value.GetProperty("written").GetInt32());
    }
}
