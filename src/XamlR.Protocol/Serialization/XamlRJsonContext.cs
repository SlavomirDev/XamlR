using System.Text.Json;
using System.Text.Json.Serialization;
using XamlR.Protocol.Messages;

namespace XamlR.Protocol.Serialization;

/// <summary>
/// Source-generated System.Text.Json metadata for every protocol type. Trimming and NativeAOT safe.
/// Property names are camelCase, enums are strings, <see langword="null"/> properties are omitted.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,
    AllowTrailingCommas = false,
    AllowOutOfOrderMetadataProperties = true,
    RespectNullableAnnotations = true,
    ReadCommentHandling = JsonCommentHandling.Disallow)]
[JsonSerializable(typeof(ServerMessage))]
[JsonSerializable(typeof(ServerMessage[]))]
[JsonSerializable(typeof(List<ServerMessage>))]
[JsonSerializable(typeof(ClientMessage))]
[JsonSerializable(typeof(ShowScreen))]
[JsonSerializable(typeof(UpdateValues))]
[JsonSerializable(typeof(Navigate))]
[JsonSerializable(typeof(Back))]
[JsonSerializable(typeof(DeviceCall))]
[JsonSerializable(typeof(ReplaceNode))]
[JsonSerializable(typeof(ErrorMessage))]
[JsonSerializable(typeof(ResumeAck))]
[JsonSerializable(typeof(HelloAck))]
[JsonSerializable(typeof(ClientHello))]
[JsonSerializable(typeof(ClientEvent))]
[JsonSerializable(typeof(Resume))]
[JsonSerializable(typeof(ClientReplay))]
[JsonSerializable(typeof(ClientSources))]
[JsonSerializable(typeof(StaleSources))]
[JsonSerializable(typeof(SourceValues))]
[JsonSerializable(typeof(QueuedEvent))]
[JsonSerializable(typeof(List<QueuedEvent>))]
[JsonSerializable(typeof(ReplayAck))]
[JsonSerializable(typeof(ReplayResult))]
[JsonSerializable(typeof(ScreenRule))]
[JsonSerializable(typeof(ResourcePack))]
[JsonSerializable(typeof(SetTicket))]
[JsonSerializable(typeof(XamlR.Protocol.Caching.TemplateContent))]
[JsonSerializable(typeof(XamlR.Protocol.Xaml.ControlManifest))]
[JsonSerializable(typeof(List<XamlR.Protocol.Xaml.ControlManifest>))]
[JsonSerializable(typeof(XamlR.Protocol.Xaml.XamlControlDescriptor))]
[JsonSerializable(typeof(XamlR.Protocol.Management.ValidationReport))]
[JsonSerializable(typeof(XamlR.Protocol.Management.DesignerManifest))]
[JsonSerializable(typeof(XamlR.Protocol.Management.ScreenRecord))]
[JsonSerializable(typeof(XamlR.Protocol.Management.ScreenSummary))]
[JsonSerializable(typeof(List<XamlR.Protocol.Management.ScreenSummary>))]
[JsonSerializable(typeof(XamlR.Protocol.Management.SaveScreenRequest))]
[JsonSerializable(typeof(XamlR.Protocol.Management.ValidateScreenRequest))]
[JsonSerializable(typeof(XamlR.Protocol.Authoring.XamlScreenMeta))]
[JsonSerializable(typeof(DataSourceRef))]
[JsonSerializable(typeof(DataSourceDescriptor))]
[JsonSerializable(typeof(UploadHandlerDescriptor))]
[JsonSerializable(typeof(List<UploadHandlerDescriptor>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class XamlRJsonContext : JsonSerializerContext
{
}
