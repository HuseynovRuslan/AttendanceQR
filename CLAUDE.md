# AttendanceQR / QRLog

QR-based staff attendance, sold as a SaaS. Three companies use it in production
(Bakı Abadlıq Xidməti, CleanFix, EastCaf) — around 114 employees. **Everything user-facing is in
Azerbaijani.**

An employee scans a printed QR poster at their site; the app checks where they are, which device
they are on, and takes a selfie, then records the check-in. Admins get attendance boards, reports,
payroll and announcements.

## Stack

- **Backend** — .NET 10, ASP.NET Core, EF Core + Npgsql. Migrations apply themselves at startup.
- **Frontend** — React 19 + Vite + TypeScript. Employee screens use Tailwind; the admin panel uses
  the semantic classes in `frontend/src/theme.css`.
- **Infra** — Docker Compose on one VM, Caddy for TLS, Cloudflare R2 for photos, AWS Rekognition for
  face matching, Web Push for notifications.

## Layout

    src/AttendanceQR.Domain          entities, enums
    src/AttendanceQR.Application     interfaces, options
    src/AttendanceQR.Infrastructure  EF Core, services, migrations
    src/AttendanceQR.Api             controllers, background jobs
    frontend/src/pages               employee screens + pages/admin
    landing/                         qrlog.az marketing site (Astro, AZ/RU/EN) — static, not a service
    ops/                             backups, watchdog, staging deploy, landing build

Plain layered architecture — controllers, contracts, services. No MediatR, no CQRS, despite what the
folder names might suggest.

## Rules that are not obvious

**Multi-tenancy is fail-closed.** Every tenant-scoped entity has a global query filter. An API
request that cannot be attributed to a company is rejected, not defaulted — it used to fall through
to one company's data. `IgnoreQueryFilters()` is allowed in exactly two places: the super-admin
controller and the group console, both gated on an employee-id allowlist rather than a role.

**A check-in is never blocked by anything optional.** Not by a missing photo, not by face detection,
not by notifications. Someone whose camera fails must still be able to record that they came to
work — their pay depends on that record. Optional checks flag; they do not stop.

**`EmployeeUpdateRequest` null-defaults every field.** A partial update blanks what it omits. Adding
a field to `Employee` means adding it to *every* `updateEmployee(` caller in the frontend.

**A rotation replaces the weekly calendar, it does not layer on it.** `Location.WorkDaysMask` is a
7-day bitmask, so it cannot express "every other day" (a 2-day cycle drifts across the week). An
employee with `WorkCycleDays` set ignores the mask entirely — see `AttendanceCalculator`
`.IsScheduledWorkingDay`, the one place this is decided, and `WorkCycle.Apply`, the one place it is
written. Holidays (`NonWorkingDay`) still apply on top.

**A day's shift is picked in one place.** `ShiftResolver` (behind `ShiftOverrideMap.ScheduleFor`) decides
which schedule judges a person's day: that day's plan row (`ShiftOverride` — a planned shift, a cover, or the
company's «İstirahət», which is the person's own hours on a day that is not a working day), else their own shift —
and an edited shift as it stood on that date (revision rows: `RevisionOfId`, `ValidUntil`). Never look a schedule
up by id for a day's arithmetic, and never change a shift's hours with SQL: the edit endpoints keep the old
version so past days are not re-judged; a direct update skips that. The plan screen is `/admin/schedules`
(`ShiftPlanController`); recurrence is written out day by day when saved, not kept as a rule.

**The equipment register mirrors the spreadsheet, not the devices.** `/admin/equipment` is one row
per *person*, with the columns of "İT AVADANLIQLARININ SİYAHISI" — the file it is imported from has no
inventory numbers and describes kit in prose ("1 ədəd masaüstü ofis kompüteri, 2 ədəd monitor HP 27"),
so a row-per-device model would mean inventing identifiers and guessing counts out of free text. The
import matches on "Sıra №", so re-uploading an edited file updates rows instead of doubling the
register, and it links a name to a staff record only on an exact match: the register writes surname
first with a patronymic and the staff list often does not, so a fuzzy match would hang one person's
laptops on another — and nobody goes looking for a wrong link. Unlinked rows stay in the register; the
admin links them by hand.

**Change requests are switched on twice, and never company-wide.** `Approvals__Enabled` (production's compose file
says `"false"`) and then an `ApprovalArea` per structure or branch, made by a Company administrator. A branch in no
structure is never in an area. Inside an area a direct change is refused to anybody who does not hold
`requests.decide` there, read from the permission model in every AuthzMode, so a Legacy Manager role is not a way
around it. Adding a person goes through `NewEmployee` on both paths, the desk and an approved request. See
`docs/tesdiq-sistemi-faza1.md`.

**A value in `.env` alone reaches nothing.** Compose only passes variables named in the service's
`environment:` block. Add it in both places.

**Never reintroduce:** a lateness ("Gecikmə") display measured against the branch's general hours — removed on
purpose, every employee has their own hours. The one sanctioned lateness is the opt-in «İşçi gecikdi»
notification (owner's decision, 26.11.2026), judged by the person's OWN shift for the day and never for a flexible
schedule, holiday, leave or rest day — `NotificationLateness`, the only place it is decided; the Sora font — it has no Azerbaijani `ə`; a single-use QR nonce — it breaks the printed
poster; a free-text position input — job titles come from the `JobPositions` catalogue.

## Working on it

    docker compose up --build          # local: frontend 8081, backend 8080, postgres 15432
    dotnet test                        # 134 backend tests
    cd frontend && npm run build       # typecheck + build
    cd frontend && npm run e2e         # role E2E suite against test.qrlog.az — see frontend/e2e/README.md

Push to `staging` and it deploys itself to https://test.qrlog.az within a couple of minutes (not during the
scan peaks). Staging runs on the production host, so it builds only the branch's CODE: its compose files, env
file and deploy script come from the production checkout and change only through `main` and a production
release, and a push that changes `docker-compose.staging.yml` or `docker-compose.limits.staging.yml` is
refused. Never start staging's compose by hand. See `ops/README.md`, «Staging — test.qrlog.az».
Production is deployed by hand from `main`, and **never between 07:30–09:30 or 17:00–19:00** — those
are the scan peaks, and a mistake there means nobody can clock in.

See `ops/README.md` for backups, monitoring and the staging environment.
