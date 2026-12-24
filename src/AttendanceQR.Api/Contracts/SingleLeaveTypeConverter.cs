using System.Text.Json;
using System.Text.Json.Serialization;
using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Api.Contracts;

/// <summary>
/// A leave request's type is one type (HR Faza 0D, G3b). The API's enum converter (Program.cs, left as it is) reads a
/// comma list of names as their bitwise OR — "Sick, Rest" is 1 | 4 = 5, BusinessTrip — so a type nobody named was
/// filed, and the desks could not tell it from a BusinessTrip sent as itself. This converter, on
/// <see cref="LeaveRecordRequest.Type"/> alone, refuses any string with a comma in it, with the same 400 an unknown
/// name has always had; everything else is read and written exactly as before, by the API's own converter: a name
/// case-blind, a number bare or in quotes.
///
/// A number the enum does not name (6, 99, -1) still binds here, on purpose: refusing it is the desks' check
/// (LeaveRecordOperations, 400 «LeaveTypeInvalid»), and its answer stays the one it is.
/// </summary>
public sealed class SingleLeaveTypeConverter : JsonConverter<LeaveType>
{
    private static readonly JsonStringEnumConverter Api = new();

    private JsonConverter<LeaveType>? _api;

    private JsonConverter<LeaveType> Inner(JsonSerializerOptions options) =>
        _api ??= (JsonConverter<LeaveType>)Api.CreateConverter(typeof(LeaveType), options)!;

    public override LeaveType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // GetString, not the raw bytes: an escaped comma (\u002C) is a comma too.
        if (reader.TokenType == JsonTokenType.String && reader.GetString()!.Contains(','))
            throw new JsonException(); // no message: the serializer words it and adds the path, as for an unknown name
        return Inner(options).Read(ref reader, typeToConvert, options);
    }

    public override void Write(Utf8JsonWriter writer, LeaveType value, JsonSerializerOptions options) =>
        Inner(options).Write(writer, value, options);
}
