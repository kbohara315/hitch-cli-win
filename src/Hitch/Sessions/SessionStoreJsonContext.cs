using System.Text.Json.Serialization;

namespace Hitch.Sessions;

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(SessionRecord))]
internal partial class SessionStoreJsonContext : JsonSerializerContext;
