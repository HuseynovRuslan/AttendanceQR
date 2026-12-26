# Qrafik tarixçəsi və bağlanmış maaş aylarının dondurulması — plan

*08.12.2026 · PR #95-in davamı (DAT-002 / DAT-003, ikinci baxış, bənd 6) · **yalnız plan, kod yazılmayıb***

## 1. Problem

Keçmiş ayın maaşı hər açılışda **bu günkü** parametrlərlə yenidən hesablanır. Bəzi giriş məlumatlarının tarixçəsi
var, bəzilərinin yoxdur. Tarixçəsi olmayan parametr dəyişəndə keçmiş ayın rəqəmləri səssizcə dəyişir: mühasib
noyabr ayının maaşını ödəyib, dekabrda eyni hesabatı açır və başqa rəqəm görür.

| Giriş | Tarixçə var? | Dəyişəndə keçmiş aya təsiri |
|---|---|---|
| Növbənin saatları və günləri (`Schedule`) | **Var** — `RevisionOfId` / `ValidUntil` | Keçmiş gün köhnə versiya ilə qiymətləndirilir ✓ |
| Günün planı (`ShiftOverride`) | **Var** — gün-gün yazılır | ✓ |
| Filialın iş həftəsi (`Location.WorkDaysMask`) | Yoxdur | Keçmiş ayın norması dəyişir. Saxlanmış günlər köhnə qərarı saxlayır → `DayOffOnWorkingDay` / `AbsentOnNonWorkingDay` |
| Rotasiya (`WorkCycleDays/OnDays/Anchor`) | Yoxdur | Eyni |
| Təyin olunmuş növbə (`Employee.ScheduleId`) | Yoxdur | Eyni |
| Şəxsi iş saatı (`WorkStart/WorkEnd`) | Yoxdur | Eyni |
| Filial (`Employee.LocationId`) | Qismən: gün qeydi öz filialını saxlayır, qeydsiz gün isə hazırkı filiala görə qiymətləndirilir | Qeydsiz günlərin norması dəyişir |
| **Aylıq maaş** (`MonthlySalary`) | **Yoxdur, audit də yoxdur** | Dekabrdakı artım noyabrı yenidən hesablayanda noyabra da tətbiq olunur |
| Bayramlar (`NonWorkingDay`) | Yoxdur, keçmiş tarixə əlavə və silmə mümkündür | Keçmiş ayın norması dəyişir |
| Məzuniyyətlər (`LeaveRecord`) | Keçmiş tarixə yazıla bilir, gün qeydləri yenidən qurulur | Keçmiş ayın tutulması dəyişir |
| Davamiyyət düzəlişi, «Qayıb yaz», öz düzəlişi | Gün qeydini yenidən qurur | Tutulma dəyişir. Açıq ay üçün bu, məqsədli davranışdır |
| İşə qəbul / işdən çıxma tarixi | Audit var (`EmploymentDatesChanged = 48`; budaqda 47 idi, inteqrasiyada 48 oldu), versiya yoxdur | Keçmiş ayların mütənasib hesabı dəyişir |
| Offline skan (keçmiş günə gecikmiş yazı) | Gün qeydini yenidən qurur (`SummaryRebuildWorker`) | Keçmiş gün dəyişə bilər |

## 2. Məqsəd

1. **Bağlanmış ay heç vaxt səssizcə dəyişmir.** Bağlanmış ayın hesabatı bağlanış anındakı rəqəmləri göstərir.
2. Bağlanışdan sonrakı düzəliş görünən olur: ya qadağan edilir, ya da ayrıca düzəliş kimi yazılır. Hansı yolun
   seçilməsi sahibin və mühasibin qərarıdır (bölmə 5).
3. Açıq ay əvvəlki kimi canlı hesablanır.

## 3. A hissəsi — qrafik tarixçəsi (effektiv tarixli parametrlər)

Prinsip: `Schedule` revizyalarında artıq işləyən nümunəni təkrarlamaq. Hər dəyişiklik köhnə vəziyyəti
«`ValidUntil` gününə qədər» sətri kimi saxlayır. Günün sualına tək bir resolver cavab verir — CLAUDE.md-dəki «günün
növbəsi bir yerdə seçilir» qaydası.

| # | Nə | Necə | Oxuyan |
|---|---|---|---|
| A1 | İşçinin təyinatı: filial, növbə, şəxsi saat, rotasiya | `EmployeeAssignmentRevision` (EmployeeId, ValidUntil, LocationId, ScheduleId, WorkStart, WorkEnd, WorkCycle*). Bu sahələri dəyişən **bütün** endpoint-lər revizya yazır (`AdminController` update/move, `WorkCycle.Apply`, toplu əməliyyatlar) | `ShiftResolver` / `EffectiveShift.Resolve`-dan əvvəl `AssignmentAt(employee, date)`. Gecə işi, maaş norması (`PayrollNormDaysAsync`), tabelin fallback-i |
| A2 | Filialın iş həftəsi | `LocationWeekRevision` (LocationId, WorkDaysMask, ValidUntil) | Eyni resolver |
| A3 | Aylıq maaş | `SalaryRevision` (EmployeeId, MonthlySalary, ValidFrom, ChangedBy, Reason) + yeni audit hadisəsi (`SalaryChanged`; ən böyük mövcud nömrədən sonrakı ilk boş nömrə: 11.12-dəki birləşmədən sonra 55 `ScanKeptForReview`-dir, yəni 56 — açıq PR-larla yoxlanılaraq və `AuditEventTypeNumbersTests`-ə yazılaraq) | `PayrollMath`: ayın maaşı. Ay ortasında dəyişiklik → qərar siyahısı, Q-13 |
| A4 | Bayramlar | Bağlanmış aya düşən bayramı əlavə etmək və silmək qadağandır (bölmə 4-dəki qoruyucu). Açıq ayda səbəb və audit | — |

**Tarixçə yalnız miqrasiya günündən başlayır.** Mövcud dəyərlər açıq başlanğıclı ilk sətir kimi yazılır.
Miqrasiyadan əvvəlki dəyişikliklər bərpa edilmir və **təxmin edilmir**: o aylar bu gün olduğu kimi qalır. Bunu
ayların bağlanması (B hissəsi) qoruyur.

## 4. B hissəsi — bağlanmış maaş ayının dondurulması

### B1. Model

- `PayrollPeriod`: TenantId, Year, Month, Status (`Open` / `Closed`), ClosedAtUtc, ClosedByEmployeeId, Comment,
  Version. Açar: (TenantId, Year, Month) unikaldır. Ay heç vaxt filial üzrə bağlanmır, yalnız şirkət üzrə —
  filial süzgəci ikiqat hesablama riski daşıyır (bax `docs/maas-tabel-uygunsuzlugu.md`, hal G).
- `PayrollSnapshotLine`: PeriodId, Version, EmployeeId və bağlanış anındakı ad, filial, vəzifə. Həmçinin
  `PayrollRow`-un bütün rəqəmləri: maaş, norma, ödənilən gün, qayıb, ödənişsiz, hesablanan, çıxılan, ödəniləcək.
  Qeydlər, ay sətirləri (JSON) və hesablama versiyası (`PayrollMath` dəyişəndə artırılan sabit) də saxlanılır.
- Bağlanmış ayın `GET /api/reports/payroll` cavabı və Excel faylı **snapshot-dan** oxunur. Faylın başında
  «Bağlanıb: dd.MM.yyyy, Ad Soyad» yazılır.

### B2. Bağlama və yenidən açma

- Yeni icazə: `payroll.close`, şirkət səviyyəsində. Hadisələr: `PayrollMonthClosed`, `PayrollMonthReopened`.
- Ay bitməmiş bağlanmır (`to < today`).
- Bağlamadan əvvəl ekran xəbərdarlıqları göstərir: `EmploymentUnknown`, `NoHireDate`, `NoTerminationDate`,
  `MissingDayRows` olan sətirlərin sayı. Bunlar bağlamağa mane olurmu, yoxsa yalnız təsdiq istəyir? Bu, qərar
  siyahısının Q-14 sualıdır.
- Yenidən açma səbəb tələb edir və audit-ə yazılır. Yenidən bağlananda **yeni versiya** yaranır, köhnə snapshot
  silinmir. Hər versiya ayrıca Excel kimi yüklənə bilir.

### B3. Bağlanmış aya toxunan yazılar — tək qoruyucu

`ClosedPeriods.EnsureOpenAsync(db, dates)`. Keçmiş günü dəyişən **hər** yazıcı onu çağırır:

- `AdminAttendanceController` — yaratma, redaktə, ləğv;
- `AbsenceMarksController`;
- `AdminLeaveController`;
- `ShiftPlanController` və `ShiftOverridesController`;
- `AdminCalendarController` — bayramlar;
- `SetEmploymentDates`;
- maaşın dəyişməsi;
- filial həftəsi və növbə redaktəsi;
- öz düzəlişinə qərar;
- `PlanRebuilds` / `SummaryRebuildWorker`.

Gecə işi bağlanmış günə toxunmur: yalnız dünəni yazır. Backfill isə 60 günə qədər geri gedə bilər, ona görə o da
yoxlanılmalıdır.

**Offline skan** bağlanmış aya düşə bilər, çünki telefon günlərlə offline qala bilər. Skan **sübutdur** və həmişə
yazılır (CLAUDE.md: check-in heç nəyə görə bloklanmır). Bağlanmış ayın gün qeydi isə yenidən qurulmur. Skan
«bağlanmış aya düşən skan» siyahısında görünür.

### B4. Bağlanışdan sonrakı düzəliş — üç variant

| | Variant | Necə işləyir | Mənfi tərəfi |
|---|---|---|---|
| (i) | **Sərt qadağa** | Bağlanmış aya yazı `409 PeriodClosed` alır. Düzəliş yalnız yenidən açma ilə mümkündür (audit) | Yenidən açma ödənilmiş məbləği dəyişir, mühasib fərqi əl ilə izləyir |
| (ii) | **Növbəti ayda düzəliş** | Yazı qəbul olunur. Canlı hesab ilə snapshot arasındakı fərq növbəti açıq ayın maaşında ayrıca «Əvvəlki ay üzrə düzəliş» sətri kimi çıxır | Daha mürəkkəbdir, düzəlişin özü də bağlanmalıdır |
| (iii) | (i) + (ii) | Davamiyyət və məzuniyyət (ii) ilə, maaş və tarix dəyişiklikləri (i) ilə | — |

**Tövsiyə:** birinci addımda (i) — sadə və aydındır, heç nə səssiz dəyişmir. (ii) mühasib istəsə ikinci addımda
gəlir. Bu mühasibat qaydasıdır, ona görə **sahibin qərarı** tələb olunur.

## 5. Sahibin və mühasibin qərarı tələb olunan suallar

1. Bağlanışdan sonrakı düzəliş: (i), (ii) yoxsa (iii)? (B4)
2. Bağlamaq kimin hüququdur: yalnız Company admin, yoxsa ayrıca mühasib rolu?
3. Xəbərdarlıqlı sətirlər (`EmploymentUnknown`, `MissingDayRows` və s.) bağlamağa mane olurmu?
4. Ay ortasında maaş dəyişikliyi necə hesablanır: günlərə mütənasib, yoxsa ayın 1-dəki maaş? (`maas-qerar-siyahisi.md`, Q-13)
5. Snapshot nə qədər saxlanılır? Maaş sənədləri üçün qanuni saxlama müddəti hüquqşünasla təsdiqlənməlidir.

## 6. Mərhələlər

| Faza | Məzmun | Asılılıq |
|---|---|---|
| 1 | `PayrollPeriod` + snapshot + bağla/aç + bağlanmış ayı snapshot-dan oxumaq + əsas yazıcılarda qoruyucu + audit | Sahibin cavabı: B4 |
| 2 | `SalaryRevision` + maaş dəyişikliyinin auditi (indi heç audit yoxdur) | Q-13 |
| 3 | Təyinat və filial həftəsi tarixçəsi (A1, A2); `DayOffOnWorkingDay` qeydi yalnız miqrasiyadan əvvəlki aylar üçün qalır | Faza 1 |
| 4 | Növbəti ayda düzəliş sətirləri — seçilərsə (B4-ii) | Faza 1 |

**Testlər (hər faza üçün).** Bağlanmış ayın maaşı aşağıdakılardan sonra dəyişmir:

- maaş dəyişikliyi;
- növbənin yenidən təyini;
- filial həftəsinin dəyişməsi;
- bayramın əlavə edilməsi;
- keçmiş məzuniyyət;
- davamiyyət düzəlişi;
- işə qəbul tarixinin dəyişməsi.

Bundan başqa yoxlanılır:

- yenidən açma audit yazır və yeni versiya yaradır;
- Excel-də bağlanış möhürü var;
- offline skan bağlanmış ayda yazılır, gün qeydi isə yenidən qurulmur.
