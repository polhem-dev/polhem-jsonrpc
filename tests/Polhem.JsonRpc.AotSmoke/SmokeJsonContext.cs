using System.Text.Json.Serialization;

namespace Polhem.JsonRpc.AotSmoke;

[JsonSerializable(typeof(AddArgs))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(PayloadArgs))]
[JsonSerializable(typeof(StreamItem))]
[JsonSerializable(typeof(StreamResult))]
internal sealed partial class SmokeJsonContext : JsonSerializerContext
{
}
