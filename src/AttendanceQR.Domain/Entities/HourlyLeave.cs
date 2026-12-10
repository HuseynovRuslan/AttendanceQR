using AttendanceQR.Domain.Enums;

namespace AttendanceQR.Domain.Entities;

/// <summary>
/// «Saatlıq icazə» — a few hours off inside one working day: the employee asks (date, from, to, why), an authorised
/// manager approves or rejects, or enters one directly. Switched per company (TenantFeatures.HourlyLeave).
///
/// Its own table, NOT a <see cref="LeaveRecord"/>. Every reader of LeaveRecords — the tabel, the board, payroll, the
/// lateness notification, the absence marks — assumes a row means the WHOLE day; one hourly row there would make a
/// present person read as on leave all day. Kept apart, nothing that reads whole-day leave can mistake it for one,
/// and the day arithmetic takes it in at exactly one place (<c>AttendanceCalculator.ApplyHourlyLeave</c>).
///
/// The interval is stored as absolute instants, resolved once when it is entered against the person's shift for
/// <see cref="Date"/>: on a night shift 22:00–06:00 a leave «02:00–04:00» belongs to the night that started on
/// <see cref="Date"/>, i.e. the next calendar morning. A later change to the person's shift does not move it.
///
/// Nothing is ever deleted: a withdrawn request is Cancelled, a taken-back grant is Revoked, both keep who and when.
/// Switching the feature off for the company leaves every row — and the reports that already counted them — as is.
/// </summary>
public class HourlyLeave : ITenantScoped
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    /// <summary>The working day it belongs to — the shift's own date (a night shift's small hours belong to the
    /// evening the shift started). The day the reports put it on.</summary>
    public DateOnly Date { get; set; }

    public DateTime StartsAtUtc { get; set; }

    public DateTime EndsAtUtc { get; set; }

    /// <summary>EndsAtUtc − StartsAtUtc, in whole minutes, as entered.</summary>
    public int Minutes { get; set; }

    /// <summary>Paid (the default) or unpaid. Set by the authorised manager who grants it — an employee's request
    /// arrives as paid and the decider may change it.</summary>
    public bool IsPaid { get; set; } = true;

    /// <summary>Why — required, entered by whoever asked for it.</summary>
    public string Reason { get; set; } = string.Empty;

    public HourlyLeaveStatus Status { get; set; } = HourlyLeaveStatus.Pending;

    /// <summary>Who asked: the employee themself, or the manager who entered it directly.</summary>
    public Guid RequestedByEmployeeId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Who approved, rejected or revoked it (null while pending or when the employee withdrew it).</summary>
    public Guid? DecidedByEmployeeId { get; set; }

    public DateTime? DecidedAtUtc { get; set; }

    /// <summary>The decider's note — required to reject or revoke, optional to approve.</summary>
    public string? DecisionNote { get; set; }

    /// <summary>The phone's id for the request, so a submit retried over a bad connection is one request, not two.</summary>
    public Guid? ClientRequestId { get; set; }
}
