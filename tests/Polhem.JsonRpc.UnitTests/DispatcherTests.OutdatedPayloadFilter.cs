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
