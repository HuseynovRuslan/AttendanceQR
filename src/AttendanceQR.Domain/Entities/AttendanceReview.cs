namespace AttendanceQR.Domain.Entities;

/// <summary>
/// Why an attendance record waits for a person (<see cref="AttendanceRecord.ReviewReason"/>). The owner's rule of
/// 08.12.2026: no real arrival or departure may be lost, and none refused without cause — so where a scan cannot tell what
/// it means, it decides nothing, deletes nothing, and sets the case aside with everything it saw.
/// </summary>
public static class AttendanceReview
{
    /// <summary>
    /// A morning stretch left open on a night worker's day, which the evening arrival used to DELETE
    /// («StrayMorningReplaced»): it may be a repeat of the night's exit, real morning work whose exit was not scanned, a
    /// morning an admin typed in, or a day with a «çıxışı unutdum» claim waiting. Now it is kept — closed at its own
    /// check-in, so the evening arrival can open the night, and set aside as a system void, so it counts for nothing until
    /// somebody decides (exactly what the deletion did to the day, minus the deletion).
    /// </summary>
    public const string MorningParked = "MorningParked";

    /// <summary>
    /// A scan that would have closed a stretch into something longer than a hand-typed stretch may be (over 28 hours), or
    /// a late scan after noon that may be last night's end but may as well be an arrival. The stretch stays open (it is
    /// on «Çıxışı unudulan günlər» like any forgotten check-out) and the scan's time waits beside it.
    /// </summary>
    public const string CheckOutDeferred = "CheckOutDeferred";

    /// <summary>The void reason a parked morning carries — read by people, on the record and in the audit log.</summary>
    public const string ParkedVoidReason =
        "Avtomatik kənara qoyuldu: axşam gəlişi bu açıq səhər qeydinin üstünə düşdü. Yoxlama gözləyir — qeyd, şəkil və sorğular saxlanılıb.";

    public static bool IsKnown(string? reason) => reason is MorningParked or CheckOutDeferred;

    /// <summary>Set aside by a scan and not yet decided by anybody.</summary>
    public static bool IsWaiting(AttendanceRecord record) =>
        IsKnown(record.ReviewReason) && record.ReviewResolvedAtUtc is null;

    /// <summary>A parked morning still waiting: closed at its own check-in and voided by the system, so it counts for
    /// nothing until somebody gives it its real end (or decides it was a repeat). For the employee and the claim screens it
    /// is a forgotten check-out like any other.</summary>
    public static bool IsParked(AttendanceRecord record) =>
        record.ReviewReason == MorningParked && record.ReviewResolvedAtUtc is null && record.VoidedAtUtc is not null;

    /// <summary>Marks it decided — once; a decision already on it stays as it was.</summary>
    public static void Resolve(AttendanceRecord record, Guid decidedBy, DateTime atUtc)
    {
        if (!IsWaiting(record))
            return;
        record.ReviewResolvedAtUtc = atUtc;
        record.ReviewResolvedByEmployeeId = decidedBy;
    }
}
