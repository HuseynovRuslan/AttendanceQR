using System.Text.Json;
using System.Text.Json.Serialization;
using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Api.Contracts;

/// <summary>
/// Sets, changes or clears the prior service on a person's HR card (HR Faza 1A). <see cref="PriorService"/> null clears
/// it — back to «not known», which is not zero: zero is a value, sent as 0/0/0 with the document that says so.
/// <see cref="Version"/> is the card's version as the screen read it; a card saved by somebody else since is refused with
/// 409 instead of being overwritten.
/// </summary>
public sealed record HrPriorServiceRequest(
    HrPriorService? PriorService,
    string? Reason,
    [property: JsonRequired] int Version);

/// <summary>Prior service as the document gives it. All four are required: a year without its months is not a value.
/// Serializer attributes only — MVC validates nothing here, so this is not the record-attribute trap of LeaveNote.</summary>
public sealed record HrPriorService(
    [property: JsonRequired] int Years,
    [property: JsonRequired] int Months,
    [property: JsonRequired] int Days,
    [property: JsonRequired, JsonConverter(typeof(SinglePriorServiceSourceConverter))] PriorServiceSource Source);

/// <summary>
/// One source, not a comma list of them. The API's enum converter reads "WorkBook, Emas" as 1 | 2 = 3 — OtherDocument,
/// a document nobody named — so this refuses a comma, with the serializer's own 400; everything else (a name case-blind,
/// a number) is read exactly as the API's converter reads it, and a number the enum does not name is the endpoint's to
/// refuse (400 «PriorServiceSourceInvalid»). The same reasoning as <see cref="SingleLeaveTypeConverter"/>.
/// </summary>
public sealed class SinglePriorServiceSourceConverter : JsonConverter<PriorServiceSource>
{
    private static readonly JsonStringEnumConverter Api = new();

    private JsonConverter<PriorServiceSource>? _api;

    private JsonConverter<PriorServiceSource> Inner(JsonSerializerOptions options) =>
        _api ??= (JsonConverter<PriorServiceSource>)Api.CreateConverter(typeof(PriorServiceSource), options)!;

    public override PriorServiceSource Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // GetString, not the raw bytes: an escaped comma (\u002C) is a comma too.
        if (reader.TokenType == JsonTokenType.String && reader.GetString()!.Contains(','))
            throw new JsonException();
        return Inner(options).Read(ref reader, typeToConvert, options);
    }

    public override void Write(Utf8JsonWriter writer, PriorServiceSource value, JsonSerializerOptions options) =>
        Inner(options).Write(writer, value, options);
}
