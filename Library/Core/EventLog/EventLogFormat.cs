using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Core.EventLog;

public static class EventLogFormat
{
    public static readonly JsonSerializerOptions Json = CreateJson();
    private static JsonSerializerOptions CreateJson()
    {
        var json = new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) } };
        json.MakeReadOnly(populateMissingResolver: true);
        return json;
    }

    // One allowlist drives both writer and readers, including v1 names.
    public static string Prefix(EventCategory category) => category switch
    {
        EventCategory.Account => "ACCOUNT", EventCategory.Auth => "AUTH", EventCategory.Session => "SESSION",
        EventCategory.Currency => "CURRENCY", EventCategory.Gold => "GOLD", EventCategory.RedDiamond => "RED_DIAMOND",
        EventCategory.BlueDiamond => "BLUE_DIAMOND", EventCategory.Equipment => "EQUIPMENT",
        EventCategory.EquipmentEnhance => "EQUIPMENT_ENHANCE", EventCategory.EquipmentUpgrade => "EQUIPMENT_UPGRADE",
        EventCategory.EquipmentOption => "EQUIPMENT_OPTION", EventCategory.EquipmentSocket => "EQUIPMENT_SOCKET",
        EventCategory.EquipmentState => "EQUIPMENT_STATE", EventCategory.Item => "ITEM", EventCategory.GameplayAction => "GAMEPLAY", EventCategory.EquipOwnership => "EQUIP_OWNERSHIP", EventCategory.SaveEvidence => "SAVE_EVIDENCE",
        _ => throw new ArgumentException("Unknown event category.")
    };
    private static readonly Regex Name = new(@"\A(" + string.Join("|", Enum.GetValues<EventCategory>().Select(Prefix)) +
        @")-([0-9]{8})(?:_[0-9]{4,})?\.jsonl\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    public static bool TryGetPrefix(string name, out string prefix)
    {
        var match = Name.Match(name);
        prefix = match.Success ? match.Groups[1].Value : "";
        return match.Success && DateTime.TryParseExact(match.Groups[2].Value, "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    public static int Version(ServiceEvent e) => e.SaveReason is not null ? 5 : e.EquipmentOwnership is not null ? 4 : e.Gameplay is not null ? 3 : e.Economy is null ? 1 : 2;

    public static void ValidateEnvelope(EventEnvelope envelope)
    {
        if (envelope.Source is null || envelope.Event is null || envelope.EventVersion != Version(envelope.Event) ||
            envelope.Event.TimestampUtc.Offset != TimeSpan.Zero || envelope.Event.TimestampUtc.Year < 1000)
            throw new InvalidDataException("Event envelope mismatch.");
        envelope.Event.Validate();
        if (envelope.Event.SaveReason is { } evidence)
        {
            var source = envelope.Source;
            if (source.GroupId <= 0 || source.ChannelId <= 0 || source.InstanceId < 0 || source.RunId == Guid.Empty ||
                (evidence.Stage == SaveReasonStage.Candidate
                    ? source.Role != EventServerRole.ZoneServer || source.ZoneId <= 0
                    : source.Role != EventServerRole.GatewayServer || source.ZoneId != 0))
                throw new InvalidDataException("Invalid save evidence source.");
        }
        if (envelope.Event.Gameplay != null)
        {
            var source = envelope.Source;
            if (source.Role != EventServerRole.ZoneServer || source.GroupId <= 0 || source.ChannelId <= 0 ||
                source.ZoneId <= 0 || source.InstanceId < 0 || source.RunId == Guid.Empty)
                throw new InvalidDataException("Gameplay observation requires a group Zone source.");
        }
        if (envelope.Event.Economy != null || envelope.Event.EquipmentOwnership != null)
        {
            var source = envelope.Source;
            if (source.GroupId <= 0 || source.ChannelId <= 0 || source.InstanceId < 0 || source.RunId == Guid.Empty ||
                (source.Role == EventServerRole.GatewayServer ? source.ZoneId != 0 :
                 source.Role != EventServerRole.ZoneServer || source.ZoneId <= 0))
                throw new InvalidDataException("Economic events require a group Gateway/Zone source.");
        }
    }
}
