using AttendanceQR.Domain;
using AttendanceQR.Domain.Entities;
using AttendanceQR.Infrastructure.Multitenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace AttendanceQR.Infrastructure.Persistence;

public class AppDbContext : DbContext
{
    private readonly ITenantContext? _tenant;

    // ITenantContext is optional so the design-time factory (migrations) can build the model without
    // the DI container. At runtime it's always injected.
    public AppDbContext(
        DbContextOptions<AppDbContext> options, ITenantContext? tenant = null,
        Services.Access.IAuthzObserver? authzObserver = null)
        : base(options)
    {
        _tenant = tenant;
        AuthzObserver = authzObserver;
    }

    /// <summary>Hears today's scope decisions for the permission model's shadow comparison (Services.Access).
    /// Null outside a request — start-up jobs, design time, most tests.</summary>
    public Services.Access.IAuthzObserver? AuthzObserver { get; }

    /// <summary>The tenant every query is filtered to and every insert is stamped with. Referenced by
    /// the query filters below — EF re-reads it per query, so it tracks the current request's tenant.
    /// FAIL-CLOSED: throws when no tenant is resolved (or, design-time, when there is no context at
    /// all) instead of defaulting to tenant #1 — see <see cref="ITenantContext.TenantId"/>. Only the
    /// design-time factory constructs this without a context, and that path builds the model without
    /// ever executing a query, so it never reads this.</summary>
    public Guid CurrentTenantId => _tenant is not null
        ? _tenant.TenantId
        : throw new InvalidOperationException(
            "AppDbContext was constructed without an ITenantContext (design-time factory) and something " +
            "tried to run a tenant-scoped query or save through it.");

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Employee> Employees => Set<Employee>();
    public DbSet<Location> Locations => Set<Location>();
    public DbSet<Structure> Structures => Set<Structure>();
    public DbSet<AccessRole> AccessRoles => Set<AccessRole>();
    public DbSet<RoleAssignment> RoleAssignments => Set<RoleAssignment>();
    public DbSet<AuthzShadowEvent> AuthzShadowEvents => Set<AuthzShadowEvent>();
    public DbSet<ChangeRequest> ChangeRequests => Set<ChangeRequest>();
    public DbSet<ChangeRequestEvent> ChangeRequestEvents => Set<ChangeRequestEvent>();
    public DbSet<ApprovalArea> ApprovalAreas => Set<ApprovalArea>();
    public DbSet<ApproverSubstitution> ApproverSubstitutions => Set<ApproverSubstitution>();
    public DbSet<DeviceBinding> DeviceBindings => Set<DeviceBinding>();
    public DbSet<DeviceChangeRequest> DeviceChangeRequests => Set<DeviceChangeRequest>();
    public DbSet<PinResetRequest> PinResetRequests => Set<PinResetRequest>();
    public DbSet<MissedCheckoutRequest> MissedCheckoutRequests => Set<MissedCheckoutRequest>();
    public DbSet<AttendanceRecord> AttendanceRecords => Set<AttendanceRecord>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<DailySummary> DailySummaries => Set<DailySummary>();
    public DbSet<ManagedLocation> ManagedLocations => Set<ManagedLocation>();
    public DbSet<NonWorkingDay> NonWorkingDays => Set<NonWorkingDay>();
    public DbSet<LeaveRecord> LeaveRecords => Set<LeaveRecord>();
    public DbSet<Schedule> Schedules => Set<Schedule>();
    public DbSet<ShiftOverride> ShiftOverrides => Set<ShiftOverride>();
    public DbSet<ShiftAssignment> ShiftAssignments => Set<ShiftAssignment>();
    public DbSet<ShiftPlanChange> ShiftPlanChanges => Set<ShiftPlanChange>();
    public DbSet<ShiftPlanChangeItem> ShiftPlanChangeItems => Set<ShiftPlanChangeItem>();
    public DbSet<PendingSummaryRebuild> PendingSummaryRebuilds => Set<PendingSummaryRebuild>();

    public DbSet<AbsenceMark> AbsenceMarks => Set<AbsenceMark>();
    public DbSet<AttendanceSelfCorrection> AttendanceSelfCorrections => Set<AttendanceSelfCorrection>();
    public DbSet<ProcessedScan> ProcessedScans => Set<ProcessedScan>();
    public DbSet<KeptScan> KeptScans => Set<KeptScan>();
    public DbSet<ScanTelemetry> ScanTelemetry => Set<ScanTelemetry>();
    public DbSet<Announcement> Announcements => Set<Announcement>();
    public DbSet<AnnouncementRecipient> AnnouncementRecipients => Set<AnnouncementRecipient>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    // Global (NOT tenant-scoped) — a single shared operator task board. No query filter on purpose.
    // Tenant-scoped (query filter below) but NOT in the tenantScoped array above, so it has no FK to
    // Tenants and no index on TenantId. TenantPurge sweeps it because it reads the model rather than
    // that array — which is the reason it reads the model.
    public DbSet<TaskItem> Tasks => Set<TaskItem>();
    // Global (NOT tenant-scoped) — the platform super-admin's audit trail. It spans every company, so
    // (like Tasks) it carries no TenantId and gets no query filter. Append-only.
    public DbSet<SuperAdminAuditLog> SuperAdminAuditLogs => Set<SuperAdminAuditLog>();
    // Global (NOT tenant-scoped) — the operator's per-tenant billing. Spans every company, so no query
    // filter (like the audit log). One row per (tenant, year, month).
    public DbSet<TenantInvoice> TenantInvoices => Set<TenantInvoice>();
    // Global (NOT tenant-scoped) — operator broadcasts to every company's employees at once. No filter.
    public DbSet<GlobalAnnouncement> GlobalAnnouncements => Set<GlobalAnnouncement>();
    // Global (NOT tenant-scoped) — per-operator role. Who is an operator is the .env allowlist; this only
    // narrows their powers. One row per operator employee id.
    public DbSet<OperatorProfile> OperatorProfiles => Set<OperatorProfile>();
    // Global (NOT tenant-scoped) — the break-glass «keçid kodu» of a locked-out operator (B1.1). Hashes only. No filter.
    public DbSet<OperatorUnlockCode> OperatorUnlockCodes => Set<OperatorUnlockCode>();
    public DbSet<EmployeeNotification> EmployeeNotifications => Set<EmployeeNotification>();
    public DbSet<MonthlyVoteBallot> MonthlyVoteBallots => Set<MonthlyVoteBallot>();
    public DbSet<MonthlyVoteTally> MonthlyVoteTallies => Set<MonthlyVoteTally>();
    public DbSet<MonthlyWinner> MonthlyWinners => Set<MonthlyWinner>();
    public DbSet<VoteCampaign> VoteCampaigns => Set<VoteCampaign>();

    public DbSet<JobPosition> JobPositions => Set<JobPosition>();
    public DbSet<FieldVisit> FieldVisits => Set<FieldVisit>();
    public DbSet<FieldVisitChecklistItem> FieldVisitChecklistItems => Set<FieldVisitChecklistItem>();
    public DbSet<PresenceCheck> PresenceChecks => Set<PresenceCheck>();
    public DbSet<HourlyLeave> HourlyLeaves => Set<HourlyLeave>();
    public DbSet<SiteVisit> SiteVisits => Set<SiteVisit>();
    public DbSet<PendingPhotoUpload> PendingPhotoUploads => Set<PendingPhotoUpload>();
    public DbSet<PendingCheckOutPhoto> PendingCheckOutPhotos => Set<PendingCheckOutPhoto>();

    public DbSet<EquipmentRecord> EquipmentRecords => Set<EquipmentRecord>();
    public DbSet<DailyReportRecipient> DailyReportRecipients => Set<DailyReportRecipient>();
    public DbSet<DailyReportDelivery> DailyReportDeliveries => Set<DailyReportDelivery>();
    // The notification module (Api/Notifications): outbox, center, push deliveries, settings.
    public DbSet<NotificationEvent> NotificationEvents => Set<NotificationEvent>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
    public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();
    public DbSet<NotificationBranchPreference> NotificationBranchPreferences => Set<NotificationBranchPreference>();

    /// <summary>The HR card (HR Faza 1A) — one row per person, made the first time somebody saves one.</summary>
    public DbSet<EmployeeHrProfile> EmployeeHrProfiles => Set<EmployeeHrProfile>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // SearchText.Fold, said in SQL: lower(translate(x, From, To)). One rule for every search box, run by the
        // database (see SearchText for why .NET's and Postgres' own lowering cannot be mixed). The in-memory
        // test provider ignores the mapping and runs the C# body — the same rule.
        modelBuilder.HasDbFunction(typeof(SearchText).GetMethod(nameof(SearchText.Fold), [typeof(string)])!)
            .HasTranslation(args =>
            {
                var text = args[0];
                var translate = new SqlFunctionExpression("translate",
                    [text, new SqlConstantExpression(SearchText.From, typeof(string), text.TypeMapping),
                        new SqlConstantExpression(SearchText.To, typeof(string), text.TypeMapping)],
                    nullable: true, argumentsPropagateNullability: [true, false, false], typeof(string), text.TypeMapping);
                return new SqlFunctionExpression("lower", [translate],
                    nullable: true, argumentsPropagateNullability: [true], typeof(string), text.TypeMapping);
            });

        // Each entity has its own IEntityTypeConfiguration<T> in Persistence/Configurations.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);

        // Multi-tenancy: every tenant-scoped entity carries TenantId → Tenant (FK + index configured
        // centrally). Delete is Restrict so a tenant with data can't be removed out from under its rows.
        var tenantScoped = new[]
        {
            typeof(Employee), typeof(Location), typeof(AttendanceRecord), typeof(DeviceBinding),
            typeof(DeviceChangeRequest), typeof(PinResetRequest), typeof(MissedCheckoutRequest), typeof(DailySummary),
            typeof(AuditLog), typeof(ManagedLocation), typeof(NonWorkingDay), typeof(LeaveRecord),
            typeof(Schedule), typeof(ProcessedScan), typeof(Announcement), typeof(AnnouncementRecipient),
            typeof(PushSubscription), typeof(EmployeeNotification),
            typeof(MonthlyVoteBallot), typeof(MonthlyVoteTally), typeof(MonthlyWinner), typeof(VoteCampaign), typeof(JobPosition),
            typeof(FieldVisit), typeof(FieldVisitChecklistItem), typeof(PendingPhotoUpload),
            typeof(EquipmentRecord), typeof(Structure), typeof(AccessRole), typeof(RoleAssignment),
            typeof(AuthzShadowEvent), typeof(PresenceCheck),
            typeof(ChangeRequest), typeof(ChangeRequestEvent), typeof(ApprovalArea), typeof(ApproverSubstitution),
            typeof(DailyReportRecipient), typeof(DailyReportDelivery),
            typeof(NotificationEvent), typeof(Notification), typeof(NotificationDelivery),
            typeof(NotificationPreference), typeof(NotificationBranchPreference),
            typeof(KeptScan),
            typeof(HourlyLeave),
            typeof(SiteVisit),
            typeof(PendingCheckOutPhoto),
            typeof(EmployeeHrProfile),
        };
        foreach (var t in tenantScoped)
        {
            modelBuilder.Entity(t)
                .HasOne(typeof(Tenant)).WithMany()
                .HasForeignKey(nameof(Tenant) + "Id")
                .OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity(t).HasIndex(nameof(Tenant) + "Id");
        }

        // Phase 1 — the isolation boundary. Every query is automatically scoped to CurrentTenantId, so
        // one tenant can never read another's rows even if a query forgets to filter. Explicit per
        // entity (typed) so EF reliably treats CurrentTenantId as a runtime value, not a baked constant.
        modelBuilder.Entity<Employee>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<Location>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<Structure>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<AccessRole>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<RoleAssignment>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<AuthzShadowEvent>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ChangeRequest>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ChangeRequestEvent>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ApprovalArea>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ApproverSubstitution>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<AttendanceRecord>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<DeviceBinding>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<DeviceChangeRequest>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<PinResetRequest>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<MissedCheckoutRequest>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<DailySummary>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<AuditLog>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ManagedLocation>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<NonWorkingDay>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<LeaveRecord>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<Schedule>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ShiftOverride>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ShiftAssignment>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ShiftPlanChange>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ShiftPlanChangeItem>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<PendingSummaryRebuild>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<AbsenceMark>().HasQueryFilter(e => e.TenantId == CurrentTenantId);

        // A shift may belong to one branch or to the whole company (null). SetNull rather than
        // Restrict: deleting a branch must not be blocked by a shift, and must not delete a shift out
        // from under the people still assigned to it — it widens to the company instead, which is
        // visible on the schedules screen rather than silent.
        modelBuilder.Entity<Schedule>()
            .HasOne<Location>()
            .WithMany()
            .HasForeignKey(s => s.LocationId)
            .OnDelete(DeleteBehavior.SetNull);
        modelBuilder.Entity<Schedule>().HasIndex(s => new { s.TenantId, s.LocationId });
        // A shift's revisions are read with it by every resolver that loads one shift on its own.
        modelBuilder.Entity<Schedule>().HasIndex(s => s.RevisionOfId);
        // One override per person per day — «he worked two different shifts that day» is not a thing,
        // and without the constraint a double-click would leave two rows and a coin toss over which
        // one decides the hours somebody is paid for.
        modelBuilder.Entity<ShiftOverride>()
            .HasIndex(o => new { o.TenantId, o.EmployeeId, o.Date })
            .IsUnique();
        // Every read is «what applies on this date», so the date leads.
        modelBuilder.Entity<ShiftOverride>().HasIndex(o => new { o.TenantId, o.Date });
        // A standing shift is read by person and date; the history by branch, newest first; one rebuild per day.
        modelBuilder.Entity<ShiftAssignment>().HasIndex(a => new { a.TenantId, a.EmployeeId, a.From });
        modelBuilder.Entity<ShiftPlanChange>().HasIndex(c => new { c.TenantId, c.LocationId, c.CreatedAtUtc });
        modelBuilder.Entity<ShiftPlanChangeItem>().HasIndex(i => i.ChangeId);
        modelBuilder.Entity<ShiftPlanChangeItem>().HasIndex(i => new { i.TenantId, i.EmployeeId, i.Date });
        modelBuilder.Entity<PendingSummaryRebuild>().HasIndex(r => new { r.TenantId, r.Date }).IsUnique();

        // One mark per person per day — the question «did they come» has one answer, and a second row
        // would leave two people's names on the same deduction.
        modelBuilder.Entity<AbsenceMark>()
            .HasIndex(a => new { a.TenantId, a.EmployeeId, a.Date })
            .IsUnique();
        // Read per date, exactly like the overrides above it.
        modelBuilder.Entity<AbsenceMark>().HasIndex(a => new { a.TenantId, a.Date });

        // The self-correction ledger: append-only. Read «which of these days were one's own work» per person and
        // date range (the board, the profile, the tabel, the payroll), and newest-first for the list.
        modelBuilder.Entity<AttendanceSelfCorrection>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<AttendanceSelfCorrection>().HasIndex(c => new { c.TenantId, c.EmployeeId, c.AttendanceDate });
        modelBuilder.Entity<AttendanceSelfCorrection>().HasIndex(c => new { c.TenantId, c.AtUtc });
        // One answer per waiting correction: two approvers pressing at once get one approval and one 23505, never
        // two applications of the same change.
        modelBuilder.Entity<AttendanceSelfCorrection>().HasIndex(c => c.DecisionForId).IsUnique()
            .HasFilter("\"DecisionForId\" IS NOT NULL");
        modelBuilder.Entity<AttendanceSelfCorrection>().Property(c => c.Kind).HasMaxLength(40);
        modelBuilder.Entity<AttendanceSelfCorrection>().Property(c => c.Reason).HasMaxLength(500);
        modelBuilder.Entity<ProcessedScan>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<KeptScan>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<Announcement>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<AnnouncementRecipient>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<AnnouncementRecipient>().HasIndex(r => r.AnnouncementId);
        modelBuilder.Entity<PushSubscription>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        // The push endpoint is globally unique — one row per browser; re-subscribing updates that row.
        modelBuilder.Entity<PushSubscription>().HasIndex(p => p.Endpoint).IsUnique();
        // Every push looks a person's devices up by EmployeeId (PushNotifier) — at a few thousand subscriptions
        // that was a scan per send.
        modelBuilder.Entity<PushSubscription>().HasIndex(p => new { p.TenantId, p.EmployeeId });
        modelBuilder.Entity<EmployeeNotification>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        // One reminder of each kind per employee per day. The sweep skips what is already on record
        // before inserting (ReminderJob); this index is the guard for two sweeps racing, so the same
        // nudge can never be sent twice.
        modelBuilder.Entity<EmployeeNotification>()
            .HasIndex(n => new { n.TenantId, n.EmployeeId, n.Type, n.RelatedDate }).IsUnique();
        // Date-leading index for the retention job's nightly "older than N days" delete.
        modelBuilder.Entity<EmployeeNotification>().HasIndex(n => new { n.TenantId, n.CreatedAtUtc });

        // AuditLogs is the fastest-growing table (every scan writes here, rejections included) and
        // BOTH its readers filter by time: the problems screen (7-day window, polled per dashboard)
        // and the bell's "rejections today" count. Without a date-leading index each poll seq-scans
        // millions of rows within a year at 2000 employees; the bare TenantId index cannot help when
        // one tenant owns nearly the whole table.
        modelBuilder.Entity<AuditLog>().HasIndex(a => new { a.TenantId, a.CreatedAtUtc });

        // Operator billing (GLOBAL — no tenant query filter). One invoice per company per month is the
        // rule, so this unique index IS the upsert key. Money columns pinned to numeric(10,2).
        modelBuilder.Entity<TenantInvoice>()
            .HasIndex(i => new { i.TenantId, i.PeriodYear, i.PeriodMonth }).IsUnique();
        modelBuilder.Entity<TenantInvoice>().Property(i => i.Amount).HasPrecision(10, 2);
        modelBuilder.Entity<Tenant>().Property(t => t.MonthlyPriceOverride).HasPrecision(10, 2);

        // One operator-role row per employee (GLOBAL — no tenant filter). Unique index IS the upsert key.
        modelBuilder.Entity<OperatorProfile>().HasIndex(p => p.EmployeeId).IsUnique();

        // Employee of the month. One ballot per voter per period — this index IS the "one vote" rule.
        modelBuilder.Entity<MonthlyVoteBallot>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<MonthlyVoteBallot>()
            .HasIndex(b => new { b.TenantId, b.Period, b.VoterEmployeeId }).IsUnique();
        // One tally row per candidate per period — incremented, never linked back to a voter.
        modelBuilder.Entity<MonthlyVoteTally>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<MonthlyVoteTally>()
            .HasIndex(t => new { t.TenantId, t.Period, t.CandidateEmployeeId }).IsUnique();
        modelBuilder.Entity<MonthlyWinner>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<MonthlyWinner>()
            .HasIndex(w => new { w.TenantId, w.Period, w.LocationId }).IsUnique();
        modelBuilder.Entity<JobPosition>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        // The whole point of the catalogue is that one job has one spelling.
        modelBuilder.Entity<JobPosition>().HasIndex(p => new { p.TenantId, p.Name }).IsUnique();
        modelBuilder.Entity<EquipmentRecord>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<VoteCampaign>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        // One ballot per month — creating a second for the same period is a mistake, not a feature.
        modelBuilder.Entity<VoteCampaign>().HasIndex(c => new { c.TenantId, c.Period }).IsUnique();

        // Idempotency key: a client scan id is processed at most once per tenant. The unique index is
        // what makes a replayed offline scan a no-op instead of a duplicate check-in.
        modelBuilder.Entity<ProcessedScan>().HasIndex(p => new { p.TenantId, p.ClientScanId }).IsUnique();
        modelBuilder.Entity<ProcessedScan>().Property(p => p.RecordedAction).HasMaxLength(16);
        modelBuilder.Entity<ProcessedScan>().Property(p => p.RequestHash).HasMaxLength(64);
        // For the retention job: rows older than the offline-trust window can never be replayed, so
        // they are deleted nightly by this date index instead of a growing seq scan.
        modelBuilder.Entity<ProcessedScan>().HasIndex(p => new { p.TenantId, p.ProcessedAtUtc });
        // SEC-003: «did this person's phone reach the server after an offline scan's time, long before the scan itself
        // arrived?» — asked by every offline scan (OfflineScanRules.OnlineSinceScan). One person's arrivals over a
        // range: without the person in the index that is the whole tenant's month of scans for each queued tap.
        modelBuilder.Entity<ProcessedScan>()
            .HasIndex(p => new { p.TenantId, p.EmployeeId, p.ProcessedAtUtc }, "IX_ProcessedScans_Employee_ProcessedAt");

        // The durable photo-upload queue: the worker's poll is "this tenant, due now", so the index
        // leads with what it filters on. One row per record — a scan can't queue its selfie twice.
        modelBuilder.Entity<PendingPhotoUpload>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<PendingPhotoUpload>().HasIndex(p => new { p.TenantId, p.NextAttemptUtc });
        modelBuilder.Entity<PendingPhotoUpload>().HasIndex(p => p.RecordId).IsUnique();

        // The exit-selfie queue («çıxış selfisi», CheckOutPhotoWorker) — the same shape: polled by "this tenant, due now",
        // one row per record (a check-out undone and made again replaces its photo, never queues a second).
        modelBuilder.Entity<PendingCheckOutPhoto>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<PendingCheckOutPhoto>().HasIndex(p => new { p.TenantId, p.NextAttemptUtc });
        modelBuilder.Entity<PendingCheckOutPhoto>().HasIndex(p => p.RecordId).IsUnique();

        // Field visits — the board reads one day at a time; the worker reads their own day.
        modelBuilder.Entity<FieldVisit>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<FieldVisit>().HasIndex(v => new { v.TenantId, v.VisitDate });
        modelBuilder.Entity<FieldVisit>().HasIndex(v => new { v.TenantId, v.EmployeeId, v.VisitDate });
        // Checklist lines hang off a visit; every read is "the items of these visit ids".
        modelBuilder.Entity<FieldVisitChecklistItem>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<FieldVisitChecklistItem>().HasIndex(i => new { i.TenantId, i.FieldVisitId });

        modelBuilder.Entity<TaskItem>().HasQueryFilter(e => e.TenantId == CurrentTenantId);

        // Presence checks — indexes and keys in PresenceCheckConfiguration.
        modelBuilder.Entity<PresenceCheck>().HasQueryFilter(e => e.TenantId == CurrentTenantId);

        // Hourly leave («saatlıq icazə») — indexes and keys in HourlyLeaveConfiguration.
        modelBuilder.Entity<HourlyLeave>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        // Site visits («sahə ziyarəti») — indexes and keys in SiteVisitConfiguration.
        modelBuilder.Entity<SiteVisit>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        // The HR card (HR Faza 1A) — keys and the prior-service check in EmployeeHrProfileConfiguration.
        modelBuilder.Entity<EmployeeHrProfile>().HasQueryFilter(e => e.TenantId == CurrentTenantId);

        // Daily management report — recipients and what was sent to them (DailyReportConfiguration).
        modelBuilder.Entity<DailyReportRecipient>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<DailyReportDelivery>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<NotificationEvent>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<Notification>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<NotificationDelivery>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<NotificationPreference>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<NotificationBranchPreference>().HasQueryFilter(e => e.TenantId == CurrentTenantId);

        // How scans go on real phones, sent by the phones (audit 03.12.2026, P1-5). Anonymous: no employee column at
        // all. Read across companies only by the operator console; deleted after 90 days by date.
        modelBuilder.Entity<ScanTelemetry>().HasQueryFilter(e => e.TenantId == CurrentTenantId);
        modelBuilder.Entity<ScanTelemetry>().HasIndex(t => t.ReceivedAtUtc);
        modelBuilder.Entity<ScanTelemetry>().HasIndex(t => new { t.TenantId, t.ReceivedAtUtc });
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Kind).HasMaxLength(16);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Build).HasMaxLength(32);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Platform).HasMaxLength(16);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Model).HasMaxLength(64);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.OsVersion).HasMaxLength(16);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Network).HasMaxLength(64);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Outcome).HasMaxLength(48);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Steps).HasMaxLength(1000);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Flags).HasMaxLength(200);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.NoPhotoReason).HasMaxLength(16);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Message).HasMaxLength(300);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Stack).HasMaxLength(2000);
        modelBuilder.Entity<ScanTelemetry>().Property(t => t.Path).HasMaxLength(100);
    }

    // FieldLimits.Enforce: a value longer (or larger) than its column is refused here, as a FieldLimitException,
    // instead of by Postgres as an anonymous 500 — and, more to the point, the in-memory test database refuses it
    // too, which it would not on its own. See FieldLimits.
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        StampTenant();
        FieldLimits.Enforce(ChangeTracker);
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        StampTenant();
        FieldLimits.Enforce(ChangeTracker);
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
    }

    // New tenant-scoped rows get the current tenant automatically (unless already set explicitly), so
    // callers never have to remember TenantId. This is what lets the column default be dropped.
    // CurrentTenantId is read lazily — it now throws when unresolved, and a save that stamps nothing
    // (updating existing rows, or writing the un-scoped Tenants registry itself) has no tenant to need.
    private void StampTenant()
    {
        var pending = ChangeTracker.Entries<ITenantScoped>()
            .Where(e => e.State == EntityState.Added && e.Entity.TenantId == Guid.Empty)
            .ToList();
        if (pending.Count == 0)
            return;

        var tenantId = CurrentTenantId;
        foreach (var entry in pending)
            entry.Entity.TenantId = tenantId;
    }
}
