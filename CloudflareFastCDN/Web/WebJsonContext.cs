using System.Text.Json.Serialization;

namespace CloudflareFastCDN.Web
{
    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(StatusResponse))]
    [JsonSerializable(typeof(HistoryData))]
    [JsonSerializable(typeof(LogPage))]
    [JsonSerializable(typeof(ActionResponse))]
    [JsonSerializable(typeof(SubnetCacheResponse))]
    [JsonSerializable(typeof(SubnetUpdateRequest))]
    [JsonSerializable(typeof(SubnetActionResponse))]
    [JsonSerializable(typeof(QuickHttpProbeRequest))]
    [JsonSerializable(typeof(QuickHttpProbeResponse))]
    [JsonSerializable(typeof(QuickHttpProbeResult))]
    [JsonSerializable(typeof(ManualAssignRequest))]
    [JsonSerializable(typeof(ManualAssignResponse))]
    internal partial class WebJsonContext : JsonSerializerContext
    {
    }
}
