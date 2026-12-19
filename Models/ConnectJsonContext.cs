using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using KerkenezConnect.Services.NearbyShare.LocalSend;

namespace KerkenezConnect.Models
{
    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false)]
    [JsonSerializable(typeof(NetworkPacket<IdentityBody>))]
    [JsonSerializable(typeof(IdentityBody))]
    [JsonSerializable(typeof(NetworkPacket<PairBody>))]
    [JsonSerializable(typeof(PairBody))]
    [JsonSerializable(typeof(NetworkPacket<BatteryBody>))]
    [JsonSerializable(typeof(BatteryBody))]
    [JsonSerializable(typeof(NetworkPacket<ClipboardBody>))]
    [JsonSerializable(typeof(ClipboardBody))]
    [JsonSerializable(typeof(NetworkPacket<PingBody>))]
    [JsonSerializable(typeof(PingBody))]
    [JsonSerializable(typeof(NetworkPacket<NotificationBody>))]
    [JsonSerializable(typeof(NotificationBody))]
    [JsonSerializable(typeof(NetworkPacket<NotificationRequestBody>))]
    [JsonSerializable(typeof(NotificationRequestBody))]
    [JsonSerializable(typeof(NetworkPacket<NotificationReplyBody>))]
    [JsonSerializable(typeof(NotificationReplyBody))]
    [JsonSerializable(typeof(NetworkPacket<SmsRequestBody>))]
    [JsonSerializable(typeof(SmsRequestBody))]
    [JsonSerializable(typeof(SmsAddress))]
    [JsonSerializable(typeof(List<SmsAddress>))]
    [JsonSerializable(typeof(NetworkPacket<SmsRequestConversationsBody>))]
    [JsonSerializable(typeof(SmsRequestConversationsBody))]
    [JsonSerializable(typeof(NetworkPacket<SmsRequestConversationBody>))]
    [JsonSerializable(typeof(SmsRequestConversationBody))]
    [JsonSerializable(typeof(SmsMessageItem))]
    [JsonSerializable(typeof(List<SmsMessageItem>))]
    [JsonSerializable(typeof(SmsConversationItem))]
    [JsonSerializable(typeof(List<SmsConversationItem>))]
    [JsonSerializable(typeof(NetworkPacket<JsonElement>))]
    [JsonSerializable(typeof(AppSettings))]
    [JsonSerializable(typeof(List<TrustedDevice>))]
    [JsonSerializable(typeof(TrustedDevice))]
    [JsonSerializable(typeof(List<string>))]
    [JsonSerializable(typeof(NetworkPacket<ShareRequestBody>))]
    [JsonSerializable(typeof(ShareRequestBody))]
    [JsonSerializable(typeof(PayloadTransferInfo))]
    [JsonSerializable(typeof(ConnectedSessionInfo))]
    [JsonSerializable(typeof(List<ConnectedSessionInfo>))]
    [JsonSerializable(typeof(NotificationItem))]
    [JsonSerializable(typeof(List<NotificationItem>))]
    [JsonSerializable(typeof(LogEntryDto))]
    [JsonSerializable(typeof(List<LogEntryDto>))]
    [JsonSerializable(typeof(Dictionary<long, List<SmsMessageItem>>))]
    [JsonSerializable(typeof(DaemonRuntimeState))]
    [JsonSerializable(typeof(DaemonIpcCommand))]
    [JsonSerializable(typeof(NearbyVisibilityMode))]
    [JsonSerializable(typeof(NearbyTransferDirection))]
    [JsonSerializable(typeof(NearbyTransferStatus))]
    [JsonSerializable(typeof(NearbyProviderStatusDto))]
    [JsonSerializable(typeof(List<NearbyProviderStatusDto>))]
    [JsonSerializable(typeof(NearbyPeerDto))]
    [JsonSerializable(typeof(List<NearbyPeerDto>))]
    [JsonSerializable(typeof(NearbyTransferDto))]
    [JsonSerializable(typeof(List<NearbyTransferDto>))]
    [JsonSerializable(typeof(LocalSendInfoDto))]
    [JsonSerializable(typeof(LocalSendAnnouncementDto))]
    [JsonSerializable(typeof(LocalSendFileDto))]
    [JsonSerializable(typeof(Dictionary<string, LocalSendFileDto>))]
    [JsonSerializable(typeof(LocalSendPrepareUploadRequest))]
    [JsonSerializable(typeof(LocalSendPrepareUploadResponse))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    public partial class ConnectJsonContext : JsonSerializerContext

    {
    }
}
