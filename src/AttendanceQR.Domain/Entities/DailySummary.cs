using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Domain.Entities;

/// <summary>
/// One pre-computed attendance summary per employee per day, produced by the nightly job (and the
/// manual admin trigger). Reports read from here rather than recomputing over raw records.
/// Uniqueness is enforced on (EmployeeId, SummaryDate).
/// </summary>
public class DailySummary : ITenantScoped
{
    public DailySummary()
    {
        Id = Guid.NewGuid();
    }

    public Guid Id { get; set; }

    // Multi-tenancy: which company (Tenant) this row belongs to.
    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    public Guid LocationId { get; set; }

    public DateOnly SummaryDate { get; set; }

    public DateTime? CheckInAtUtc { get; set; }

    public DateTime? CheckOutAtUtc { get; set; }

    // Check-out minus check-in; 0 when the day is incomplete or absent.
    public int WorkedMinutes { get; set; }

    public DailySummaryStatus Status { get; set; }

    // Minutes past the shift start, only when Status == Late; otherwise 0.
    public int LateMinutes { get; set; }

    // Minutes worked past the shift end, only when positive; otherwise 0.
    public int OvertimeMinutes { get; set; }

    /// <summary>Minutes the check-out fell short of the shift end — the mirror of OvertimeMinutes.</summary>
    public int EarlyLeaveMinutes { get; set; }

    /// <summary>Minutes the check-in came before shift start. Separate from overtime on purpose —
    /// see AttendanceCalculator.DayComputation.</summary>
    public int EarlyArriveMinutes { get; set; }

    /// <summary>
    /// Approved hourly leave («saatlıq icazə») on this day, in minutes — paid and unpaid together, whatever the person
    /// did during it. Three figures are kept apart on purpose (AttendanceCalculator.ApplyHourlyLeave):
    ///   • <see cref="WorkedMinutes"/> — time actually present, never reduced by a leave;
    ///   • this — the leave granted;
    ///   • <see cref="PaidLeaveMinutes"/> / <see cref="UnpaidLeaveMinutes"/> — the leave NOT spent at work, split by how
    ///     it is paid, so time worked inside a granted leave is never counted twice.
    /// The minutes the day is paid for are WorkedMinutes + PaidLeaveMinutes, computed where they are shown rather than
    /// stored — a stored total would read 0 on every day written before this column existed.
    /// </summary>
    public int LeaveMinutes { get; set; }

    /// <summary>Paid hourly leave on this day that was not spent at work, in minutes. See <see cref="LeaveMinutes"/>.</summary>
    public int PaidLeaveMinutes { get; set; }

    /// <summary>Unpaid hourly leave on this day that was not spent at work, in minutes — what payroll deducts for.
    /// See <see cref="LeaveMinutes"/>.</summary>
    public int UnpaidLeaveMinutes { get; set; }
}
