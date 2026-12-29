namespace AttendanceQR.Domain.Enums;

public enum AuditEventType
{
    CheckInSuccess = 0,
    CheckInRejected = 1,
    CheckOutSuccess = 2,
    CheckOutRejected = 3,
    DeviceChangeRequested = 4,
    DeviceChangeApproved = 5,
    DeviceChangeRejected = 6,
    RecordEditedByAdmin = 7,

    // The scan never reached the server: the browser refused to give the phone's position, so there
    // was no QR to validate. Self-reported by the client, otherwise these employees are invisible.
    ScanBlockedOnDevice = 8,

    // An unrecognised device scanned from inside the geofence and was adopted without an admin
    // approving it. Also the counter behind the per-employee auto-bind rate limit.
    DeviceAutoBound = 9,

    // An admin killed a bound device. It will not be re-adopted automatically.
    DeviceBindingRevoked = 10,

    // An employee who forgot their PIN asked (anonymously, from the login screen) for a reset.
    PinResetRequested = 11,

    // An admin reset an employee's PIN off the back of a request (or dismissed a bogus one).
    PinResetResolved = 12,

    // An employee reset their OWN PIN with no admin, proving identity by face match from a bound device.
    PinResetSelfService = 13,

    // A platform operator borrowed this company's admin account for a support/setup session. Written
    // into the COMPANY's own audit, because the operator console's log is invisible from inside the
    // tenant and every edit the borrowed session makes is recorded under the admin's own id — without
    // this row the customer has no way of knowing the platform was ever in their account.
    ImpersonationStarted = 14,

    // An admin issued fresh temporary PINs to a group at once — the onboarding list, reissued. Worth
    // its own row rather than a hundred PinResetResolved ones: it invalidates every PIN already handed
    // out to those people, so "why did my PIN stop working" has an answer with a time on it.
    BulkPinReset = 15,

    // A branch's geofence was moved — its centre, its radius, or both. The one edit in the product
    // that changes who is able to clock in from where, and the reason a manager correcting their own
    // site is safe to allow: it is written down, with the distance, every time.
    LocationMoved = 16,

    // A scan that fell OUTSIDE the branch's radius and was recorded anyway, because that branch has
    // its geofence switched off (Location.RequireGeofence = false). Not a rejection and not a
    // success worth burying: it is a MEASUREMENT. A site nobody has ever managed to clock in at has
    // no position data to draw a circle from, so the wall comes down, the points are collected, and
    // the radius is then set from what people actually did rather than from a guess on a map.
    // The reason carries "lat,lng,dist" exactly like OutsideRadius, so the same screen can map it.
    CheckInOutsideFence = 17,

    // A manager handed another account a new temporary PIN or changed its login number. Written against
    // the account that CHANGED, naming the manager in the reason: since 2026-09-14 a manager may do this
    // to a fellow manager anywhere in the company, and a PIN they reset is a PIN they know — so the row
    // is what turns a quiet sign-in as somebody else into a question with a name and a time on it.
    CredentialChangedByManager = 18,

    // A branch's managers (or, without one, the company's admins) were pushed about this employee:
    // refused for a reason they can fix on the spot, or asking for a new phone. Written against the
    // employee, the reason «Kind|reached/recipients who». It is also what keeps the alert to once per
    // person, problem and day — see StaffAlertDispatcher.
    StaffAlertSent = 19,

    // A structure was created, renamed, archived or restored. Written against the employee who did it;
    // the reason names the structure and what changed.
    StructureChanged = 20,

    // A branch was put into a structure, moved to another, or taken out of one. Written against the
    // employee who did it, the reason «Branch: Old → New». Who sees a branch follows its structure once
    // structure-wide access exists, so every move is on the record.
    LocationStructureChanged = 21,

    // A role was given to somebody over an area, or taken away (Phase 3, AdminAccessController). Written
    // against the person who RECEIVED or LOST it; the reason «By {who}: {role} @ {area}». Who could do what
    // on a given day is answerable from these lines and the assignment rows, which are revoked, never deleted.
    AccessGranted = 22,
    AccessRevoked = 23,

    // A role itself was created, edited, archived or restored — its permission set is everybody's who holds
    // it, so every change is on the record. Written against the employee who did it.
    AccessRoleChanged = 24,

    // Somebody corrected their OWN day — allowed only where the company had nobody else who could (see
    // AttendanceSelfCorrection). Its own event, never folded into RecordEditedByAdmin: «who fixed their own pay»
    // is one search. The reason «{kind}: {before} → {after}. Səbəb: {why}»; the same times are kept for good in
    // AttendanceSelfCorrections.
    AttendanceSelfCorrected = 25,

    // A self-correction that waited for approval was approved (and applied) or rejected. Written against the
    // person whose day it is; the reason names the approver and their reason.
    SelfCorrectionDecided = 26,

    // The company switched «a self-correction waits for a second approval» on or off. Written against who did it.
    SelfCorrectionSettingChanged = 27,

    // 28–38 are taken on the unmerged store-visits branch (StoreVisitCheckIn … StoreVisitSettingsChanged). Left
    // free here so the two can meet without renumbering either.

    // Presence checks («Mövcudluq yoxlaması») were switched on — for how long — or off for this person. Written
    // against the person; the reason names who did it.
    PresenceCheckSettingChanged = 39,

    // An approval area (a structure, or one branch of one) was switched on or off: from then on its changes go
    // through requests, or are made directly again. Written against the person who did it; the reason names the
    // area. See ApprovalArea.
    ApprovalAreaChanged = 40,

    // A Company administrator was set to stand in for a structure's operator until a given time, or the stand-in
    // was ended early. See ApproverSubstitution.
    ApproverSubstitutionChanged = 41,

    // Somebody's plan changed: which shift, or a rest day, on which days. One row per person per change, naming
    // the days, the shifts and who made it — so «who moved me to nights?» has an answer. See ShiftPlanController.
    ShiftPlanChanged = 42,

    // A shift was switched between fixed hours and «Elastik qrafik», or its hour norm changed. Reason holds
    // the shift, the before and after, and who did it. The revision row keeps the old judgement of past days;
    // this keeps the fact that somebody changed it.
    ScheduleModeChanged = 43,

    // Somebody's role (Employee / Manager / Admin) changed, a manager's branches did, or an account was created
    // or handed over holding a role above Employee. Written against the person whose role it is, in the same
    // save as the change. Reason is JSON: who did it (and the operator behind a support session), the role and
    // the access it gave before and after, and the route and screen it came through — never a PIN, token,
    // phone or e-mail. See RoleChangeAudit.
    EmployeeRoleChanged = 44,

    // An account was switched off (deactivated) or back on: Employee.IsActive. Written against the person whose account
    // it is, in the same save as the change. Reason is JSON: which way, who did it (and the operator behind a support
    // session), and the route and screen it came through. Until 04.12.2026 nothing recorded it — three accounts at one
    // branch were switched off within two minutes, one of them a person still at work the next day, and nobody could
    // say who had done it. See ActivationAudit.
    EmployeeActivationChanged = 45,

    // SEC-003: an OFFLINE scan was recorded at the phone's time, and that time is in doubt (OfflineScanFlags) — the
    // date may have been set back. Written against the employee, in the scan's own commit; the reason is
    // «OfflineSuspicious|Giriş · gün … · telefon … · server … · why» (OfflineScanRules.Describe). Not a refusal: the
    // record stands and counts, and this row puts it on «Problemlər» until somebody checks it or voids it.
    OfflineScanSuspicious = 46,

    // An admin cleared somebody's face-match reference photo — one person, or everyone at once (one row per person, one
    // batch id). Written against the person, in the same save as the clear. Reason is JSON: who did it (and the operator
    // behind a support session), the admin's own reason, the result, and the cleared picture's key with how its deletion
    // from storage went — PhotoCleanupJob retries the ones that failed. See ReferencePhotoAudit.
    ReferencePhotoReset = 47,

    // Somebody's hire or leaving date («İşə qəbul» / «İşdən çıxma») changed — the dates the payroll prorates the salary
    // by. Written against the person, in the same save as the change. Reason is JSON: both dates before and after, the
    // reason the person who changed them gave, who did it (and the operator behind a support session), and the route
    // and screen it came through. See EmploymentDatesAudit. 48, not the 47 its branch first had: two branches took 47,
    // and the integration (integration/security-phase-0) gave this one the next free number before either was stored.
    EmploymentDatesChanged = 48,

    // 49 to 53 are the company opt-in modules' (feature/company-opt-in-modules), which reached production first
    // (10.12.2026). Their numbers may already be stored there, so they keep them.

    // The platform operator switched one of the company's opt-in features (TenantFeatures.OptIn) on or off. Written
    // into the COMPANY's own audit, in the same save as the change, so the customer can see what the platform changed
    // in their account; EmployeeId is null (the operator is not one of the company's people), Reason names the
    // feature, which way, and who did it. The operator console keeps its own row too (SuperAdminAuditLog).
    CompanyFeatureChanged = 49,

    // An hourly leave («saatlıq icazə») was asked for. Written against the person, in the same save as the request;
    // the reason names the day, the hours, the minutes and the employee's reason.
    HourlyLeaveRequested = 50,

    // An hourly leave was decided: approved (paid or unpaid), rejected, revoked, entered directly by a manager, or
    // withdrawn by the employee. Written against the person whose leave it is, in the same save as the decision; the
    // reason names which, the day and hours, the decider and their note.
    HourlyLeaveDecided = 51,

    // A manager accepted or rejected a site visit («sahə ziyarəti») — one the face check could not confirm by itself,
    // or one that reached the server more than a day after the phone says it was made. Written against the visitor;
    // the reason names the visit's day and time, the face status, the decision and the note.
    SiteVisitReviewed = 52,

    // A site visit was refused at the door: the phone reported a fake GPS, or the selfie did not match the person's
    // reference photo, or showed no face or several. Nothing was recorded as a visit, so this row is the only trace of
    // the attempt. No photo is kept.
    SiteVisitRefused = 53,

    // A scan that would have closed a stretch was kept beside it instead, for a person to decide (08.12.2026, the owner's
    // item 3; AttendanceReview.CheckOutDeferred): the stretch would have run past the hand-typed limit (28 h), or a scan
    // after noon came past last night's handover margin and may as well be an arrival. Not a refusal — the scan is
    // recorded and the phone told so. Reason: «CheckOutDeferred|why|record …|date, check-in|scan time|length».
    // 54, not the 49 its branch first had: the opt-in modules reached production with 49 first (11.12.2026 merge).
    CheckOutDeferred = 54,

    // A real scan the scan path could not decide by itself was KEPT as it came, for a person (08.12.2026, the owner's rule,
    // round 2 — KeptScan): a day already closed, an offline exit nobody confirmed, an offline tap from before the stretch on
    // the books. Not a refusal and not a record — nothing on the attendance changed, and the scan waits on «Problemlər».
    // Written against the employee, in the kept row's own commit. Reason: «Kept|reason|detail».
    // 55, not the 50 its branch first had: same reason as CheckOutDeferred.
    ScanKeptForReview = 55,

    // A day leave (LeaveRecord — məzuniyyət, xəstəlik, icazə, istirahət, ezamiyyət) was filed, from the admin desk or a
    // manager's. One row per leave written — none for a person a batch skipped — against the person it is for, in the
    // same save as the leave; the rows of one batch share a batch id. Reason is JSON (LeaveRecordAudit): who filed it
    // (and the operator behind a support session), the route, the leave's id, days and type, and whether it carried a
    // note — never the note itself, a name, a phone number, an e-mail or an identity number.
    LeaveRecordCreated = 56,

    // A day leave was removed. The same JSON, plus who had filed the leave and when. A person deleted outright takes their
    // leaves with them by cascade, and that writes no such row (HR Faza 0, G7: documented, decided before the balance
    // module).
    LeaveRecordDeleted = 57,

    // An employee answered whether their selfies may be compared by the face service: agreed, refused, or changed their
    // mind. Written against them, in the same save as the answer; the reason names the answer, the version of the text
    // they were shown and the app they gave it in. The latest answer is on the employee; this is the history.
    FaceConsentAnswered = 58,

    // A person's HR card changed (HR Faza 1A, 29.12.2026 — EmployeeHrProfile): their prior service — years, months and
    // days, and the document it was read from — set, changed or cleared. Written against the person, in the same save as
    // the change. Reason is JSON (HrProfileAudit): before and after, the reason given, who made it (and the operator
    // behind a support session) and from where — never a name, a phone number or an identity number.
    // 60, not 59: 59 is CheckInSettingsChanged on main. Every branch was checked on 29.12.2026; the highest anywhere was 59.
    EmployeeHrProfileChanged = 60,

    // Every value above is stored as a NUMBER (AuditLogs.EventType). Never change one, never reuse one, never fill a gap
    // (28–38 belong to the store-visits branch): a new event takes the next number after the highest. AuditEventTypeNumbersTests
    // and AuditEventTypeTests pin every value, so a clash or a renumbering fails CI instead of mixing two kinds of event in
    // the audit log.
}
