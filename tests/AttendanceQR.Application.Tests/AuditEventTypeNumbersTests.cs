using AttendanceQR.Domain.Enums;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// <see cref="AuditEventType"/> is stored as a NUMBER (AuditLogs.EventType). Two branches of the security phase 0 took 47
/// for different events (ReferencePhotoReset, EmploymentDatesChanged); C# accepts two members with one value, git merged
/// the two lines without a conflict, and every row written afterwards would have been unreadable as either. Found when
/// the branches were integrated (integration/security-phase-0), before either number was stored.
///
/// These pin every value: a clash, a renumbering, a reuse of a gap reserved for another branch, or a new event added
/// without its number written down here fails the build — the place to decide the next number is this list.
/// </summary>
public class AuditEventTypeNumbersTests
{
    /// <summary>Every event and the number stored for it. Never change a number here: the rows already written keep
    /// theirs. A new event takes the next number after the highest, and is added to this list in the same change.</summary>
    private static readonly IReadOnlyDictionary<string, int> Pinned = new Dictionary<string, int>
    {
        ["CheckInSuccess"] = 0,
        ["CheckInRejected"] = 1,
        ["CheckOutSuccess"] = 2,
        ["CheckOutRejected"] = 3,
        ["DeviceChangeRequested"] = 4,
        ["DeviceChangeApproved"] = 5,
        ["DeviceChangeRejected"] = 6,
        ["RecordEditedByAdmin"] = 7,
        ["ScanBlockedOnDevice"] = 8,
        ["DeviceAutoBound"] = 9,
        ["DeviceBindingRevoked"] = 10,
        ["PinResetRequested"] = 11,
        ["PinResetResolved"] = 12,
        ["PinResetSelfService"] = 13,
        ["ImpersonationStarted"] = 14,
        ["BulkPinReset"] = 15,
        ["LocationMoved"] = 16,
        ["CheckInOutsideFence"] = 17,
        ["CredentialChangedByManager"] = 18,
        ["StaffAlertSent"] = 19,
        ["StructureChanged"] = 20,
        ["LocationStructureChanged"] = 21,
        ["AccessGranted"] = 22,
        ["AccessRevoked"] = 23,
        ["AccessRoleChanged"] = 24,
        ["AttendanceSelfCorrected"] = 25,
        ["SelfCorrectionDecided"] = 26,
        ["SelfCorrectionSettingChanged"] = 27,
        // 28–38: reserved for the store-visits branch (StoreVisitCheckIn … StoreVisitSettingsChanged).
        ["PresenceCheckSettingChanged"] = 39,
        ["ApprovalAreaChanged"] = 40,
        ["ApproverSubstitutionChanged"] = 41,
        ["ShiftPlanChanged"] = 42,
        ["ScheduleModeChanged"] = 43,
        ["EmployeeRoleChanged"] = 44,
        ["EmployeeActivationChanged"] = 45,
        ["OfflineScanSuspicious"] = 46,      // #93, SEC-003
        ["ReferencePhotoReset"] = 47,        // #94, Package A
        ["EmploymentDatesChanged"] = 48,     // #95, DAT-002/003 — 47 on its branch, moved here before it was ever stored
        ["CompanyFeatureChanged"] = 49,      // #98, opt-in modules — reached production first (10.12.2026)
        ["HourlyLeaveRequested"] = 50,       // #98
        ["HourlyLeaveDecided"] = 51,         // #98
        ["SiteVisitReviewed"] = 52,          // #98
        ["SiteVisitRefused"] = 53,           // #98
        ["CheckOutDeferred"] = 54,           // integration, 08.12.2026 — a scan kept for review instead of a 28 h+ close (49 before #98 met it)
        ["ScanKeptForReview"] = 55,          // integration, 08.12.2026 round 2 — a scan the path could not decide, kept (KeptScan) (50 before #98)
        ["LeaveRecordCreated"] = 56,         // HR Faza 0C — a day leave filed (LeaveRecordAudit); highest on every branch was 55
        ["LeaveRecordDeleted"] = 57,         // HR Faza 0C — a day leave removed
        ["FaceConsentAnswered"] = 58,        // iPhone app — the employee's own answer on face comparison (56 on its branch before HR Faza 0C met it)
        ["EmployeeHrProfileChanged"] = 60,   // HR Faza 1A — the HR card's prior service changed (HrProfileAudit); 59 is CheckInSettingsChanged on main
    };

    private static readonly (int From, int To) StoreVisitsReserved = (28, 38);

    [Fact]
    public void Every_value_is_used_by_exactly_one_event()
    {
        // By NAME: two members with one value are two names on one number (GetValues would show it once).
        var clashes = Enum.GetNames<AuditEventType>()
            .GroupBy(n => (int)Enum.Parse<AuditEventType>(n))
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key}: {string.Join(", ", g)}")
            .ToList();
        Assert.True(clashes.Count == 0, "Audit event numbers used twice: " + string.Join("; ", clashes));
    }

    [Fact]
    public void Every_event_keeps_the_number_it_was_stored_with()
    {
        foreach (var (name, number) in Pinned)
        {
            Assert.True(Enum.TryParse<AuditEventType>(name, out var value), $"{name} was removed or renamed — rows stored as {number} would lose their name");
            Assert.True((int)value == number, $"{name} is now {(int)value}, but rows were stored as {number}: never renumber an audit event");
        }
    }

    [Fact]
    public void A_new_event_is_written_down_here_with_the_next_number()
    {
        var max = Pinned.Values.Max();
        foreach (var name in Enum.GetNames<AuditEventType>())
        {
            var number = (int)Enum.Parse<AuditEventType>(name);
            Assert.True(Pinned.ContainsKey(name),
                $"{name} = {number} is not pinned in AuditEventTypeNumbersTests — add it there; a new event takes {max + 1}");
        }
    }

    [Fact]
    public void Nothing_takes_the_numbers_reserved_for_the_store_visits_branch()
    {
        var inside = Enum.GetNames<AuditEventType>()
            .Where(n => (int)Enum.Parse<AuditEventType>(n) is var v && v >= StoreVisitsReserved.From && v <= StoreVisitsReserved.To)
            .ToList();
        Assert.True(inside.Count == 0, $"28–38 belong to the store-visits branch: {string.Join(", ", inside)}");
    }
}
