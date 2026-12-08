# Tabeldə «Q», maaşda tutulmayan günlər: araşdırma

*08.12.2026 · PR #95 (`fix/payroll-calculation`) · sahibin ikinci baxışı, bənd 5*

## 1. Qısa cavab

Tabel bir günü iki yolla «Q» (qayıb) yazır:

1. Saxlanmış gün qeydi (`DailySummary`) «Qayıb» deyir.
2. Gün qeydi **ümumiyyətlə yoxdur**. Bu halda tabel təqvimə baxır: işçinin bu günkü qrafikinə görə iş günüdürsə, «Q» yazır.

Maaş isə yalnız gün qeydindən tutur. Əmək müddəti daxilində «Qayıb» statuslu qeyd olmalıdır, «Gözlənilir» olmamalıdır.

Uyğunsuzluğun əsas mənbəyi ikinci yoldur. Gün qeydi olmayan iş günü tabeldə «Q» görünür, maaşda isə ödənilir (norma günüdür) və heç nə tutulmur. Bu PR-a qədər bu fərq heç yerdə görünmürdü.

İndi hər belə sətirdə `MissingDayRows` qeydi var. Qeyddə gün sayı yazılır: «N iş günü üçün davamiyyət qeydi yoxdur — maaşa daxildir, çıxılmayıb (tabeldə «Q» görünə bilər), yoxlayın». Qeyd həm ekranda, həm Excel-in «Qeyd» sütunundadır.

**Hesablama qaydası dəyişdirilməyib.** Belə günü tutmaq, ödəməmək və ya tabeldə başqa cür yazmaq sahibin qərarıdır (bölmə 5).

## 2. İki tərəf necə qərar verir

| | Tabel (`ReportQueryService.GetTabelAsync`) | Maaş (`GetPayrollAsync` → `PayrollCalendar.Build` → `PayrollMath`) |
|---|---|---|
| **Kimlər** | Aktiv və aktivləşdirilmiş işçilər, **bu günkü** filialına görə (`ScopedEmployeesAsync`, `ReportPopulation.Members`) | Dövrdə ən azı bir gün qeydi olan işçilər (`SummaryWithDaysAsync`), deaktiv olanlar da daxil |
| **Gün qeydi varsa** | Statusa görə: İ / Q / G / M / X / ÖM / İC / E / H / İs | «Qayıb» (Gözlənilir deyil) → tutulur. «Ödənişsiz» iş gününə düşürsə → tutulur. Qalan statuslar → ödənilir |
| **Gün qeydi yoxdursa** | `EffectiveShift.Resolve(...).IsWorkingDay(date)` → iş günüdürsə **«Q»**, deyilsə «H». Bayram, məzuniyyət və istirahət burada nəzərə alınmır | Norma günüdürsə **ödənilir, tutulmur**. İndi `MissingDayRows` kimi sayılır və qeyd olunur |
| **Bayram** | Yalnız «H» xanası «B»-yə çevrilir (`ApplyHolidaysAsync`). «Q» xanasına toxunulmur | Bayram norma günü deyil: nə ödənilir, nə tutulur |
| **Əmək müddəti** (işə qəbul / işdən çıxma) | Oxunmur | Müddətdən kənar günlər nə ödənilir, nə tutulur (`WorkedOutsideEmployment`, `AbsentOutsideEmployment`) |
| **Filial süzgəci** | Siyahı: **hazırkı** filial. Gün qeydləri: **qeydin öz** filialı | Gün qeydləri: qeydin öz filialı. Norma: qeydin filialı, qeyd yoxdursa hazırkı filial |
| **Quraşdırılan hesab** (`IsStillOnboarding`) | «–» | Ödənilir, `MissingDayRows` sayılmır |

## 3. Hallar

| # | Hal | Tabel | Maaş | Fərq | İndi necə görünür |
|---|---|---|---|---|---|
| A | Keçmiş iş günü, gün qeydi yoxdur. Səbəblər: gecə işi işləməyib; hesab o günlər deaktiv olub, indi aktivdir; gün başqa filialın adına yazılıb (filial süzgəcli tabel) | **Q** | Ödənilir, tutulmur | **Var** | `MissingDayRows` + sayı (yeni) |
| B | Əmək müddətindən kənar qayıb (işə qəbuldan əvvəl / işdən çıxmadan sonra) | **Q** | Tutulmur | **Var** | `AbsentOutsideEmployment` (birinci mərhələdən) |
| C | Bayram günü, gün qeydi yoxdur, qrafikə görə iş günü | **Q** («B»-yə çevrilmir) | Norma günü deyil: nə ödənilir, nə tutulur | **Var** | Yalnız tabeldə. Maaş üçün norma günü olmadığından sayılmır |
| D | Məzuniyyət və ya verilmiş istirahət günü, gün qeydi yoxdur | **Q** | Məzuniyyət: ödənilir. Ödənişsiz: ödənilir, tutulmur — proqnoz isə həmin günləri ödənişsiz sayırdı (qərar siyahısı, Q-19). İstirahət: norma günü deyil | **Var** | `UnpaidLeaveWithoutDays` + sayı (ödənişsiz üçün), qalanları `MissingDayRows` |
| E | Dövrdə ümumiyyətlə gün qeydi yoxdur (məs. yenidən aktivləşdirilən işçinin əvvəlki ayı) | Bütün iş günləri **Q** | Maaş siyahısında **yoxdur** | **Var**, əks istiqamətdə | Görünmür. Bölmə 5, (e) |
| F | Deaktiv işçi, işdən çıxma tarixi yazılmayıb | Tabeldə **yoxdur** | Deaktivləşmədən sonrakı günlər ödənilir | Var, «Q» deyil | `NoTerminationDate` + `MissingDayRows` |
| G | Ay ortasında filialı dəyişən işçi, filial süzgəcli hesabat | Yeni filialın tabelində köhnə filialdakı günlər **Q** | **Hər iki** filialın maaşı tam ayı ödəyir: qeydi olmayan günlər ödənilir. Müstəqil yoxlama: 16 dekabrda keçən 660 ₼-lıq işçi iki filialda 1 320 ₼ alır | Var: tabeldə «Q», maaşda **ikiqat hesablama** riski | Hər iki sətirdə `MissingDayRows` və `OtherBranchDays` (başqa filialda qeydi olan günlərin sayı); maaş səhifəsində istənilən əhatədə (menecerin «Hamısı»sı da) xəbərdarlıq və sətir nişanı, Excel-də 4-cü sətirdə qeyd. Şirkət üzrə «Hamısı» düzgündür |
| H | Maaş təyin edilməyib | Normal | Məbləğ «—» | Yoxdur | — |
| I | Tabel ay üzrə, maaş seçilmiş dövr üzrədir | Bütün ay | Seçilmiş günlər | Dövr fərqi | Ekranda dövr yazılır |
| J | «Gözlənilir» (növbə hələ başlamayıb, güzəşt vaxtı bitməyib) | «G» | Tutulmur | Yoxdur | — |
| K | Naməlum status və ya işçinin filialı tapılmır | **Q** | Tutulmur | Var (nadir, müdafiə xarakterli) | — |
| L | «Qayıb yaz» (`AbsenceMark`) quraşdırılan hesabda | «Q» (qeyd qoruyucunu keçir) | Gecə işi «Qayıb» yazır → tutulur | Yoxdur | — |

**A-nın ən çox rast gəlinən səbəbi — gecə işinin boşluğu.** `DailySummaryJob.BackfillAsync` yalnız **son saxlanmış günün ardınca** gələn günləri doldurur. Bir gecə tenant üzrə xəta olub sonrakı gecə uğurlu keçibsə, ortadakı gün heç vaxt avtomatik doldurulmur. O gün sonradan yalnız həmin günə toxunan düzəliş yenidən qurulmanı işə salsa dolur (`PlanRebuilds`, `SummaryRebuildWorker`). Belə gün kimin üçün olursa olsun tabeldə «Q», maaşda ödənilən gün olacaq.

## 4. Sübut

`PayrollRound2Tests.Working_days_that_passed_with_no_row_are_paid_flagged_and_printed_Q_by_the_tabel` (tests/AttendanceQR.Application.Tests):

- İşçinin gün qeydləri 4 dekabrda bitir. Səbəb gecə işinin işləməməsi və ya günlərin başqa filialda yazılması ola bilər.
- Maaş qalan **18** iş gününü ödəyir (660 ₼, heç nə tutulmur) və `MissingDayRows = 18` qeyd edir.
- Tabel həmin ayda **19** «Q» göstərir: 18 iş günü və 31 dekabr. 31 dekabr bayramdır, maaşın normasında deyil (hal C), tabelin fallback-i isə bayramı tanımır.

`Days_with_no_row_while_the_account_was_being_set_up_are_not_flagged` göstərir ki, quraşdırılan hesabın qeydsiz günləri qeyd edilmir. Tabel həmin günləri «–» yazır.

## 5. Sahib üçün seçimlər

Aşağıdakıların heç biri bu PR-da edilməyib. Hamısı ya maaş qaydasını, ya da tabeli (rəsmi sənədi) dəyişir.

| | Seçim | Təsiri | Tövsiyə |
|---|---|---|---|
| (a) | **İndiki kimi:** qeydsiz gün ödənilir, sətir qeyd olunur | Heç kim səhvən pul itirmir. Mühasib siyahını yoxlayır | **Bu PR-da tətbiq edilib** |
| (b) | Qeydsiz iş gününü qayıb kimi tutmaq | Gecə işinin xətası, deaktiv dövr və filial dəyişikliyi işçinin maaşından çıxılar. Sübutsuz cəza olar (bax `IsStillOnboarding`: «sübutun yoxluğu ilə mühakimə edilmir») | **Tövsiyə edilmir** |
| (c) | Boşluqları mənbədə doldurmaq: gecə işində **orta** boşluqları da tapıb doldurmaq və ya boş gün üçün xəbərdarlıq | Hal A-nın əsas səbəbi aradan qalxır. Qayda dəyişmir | Tövsiyə edilir, ayrıca texniki tapşırıq |
| (d) | Tabelin fallback-ində bayram, məzuniyyət və istirahəti nəzərə almaq: «Q» əvəzinə «B» / «M» / «X» / «ÖM» / «İs» | C və D hallarında tabel düzgün olur. **Tabelin rəqəmləri dəyişir** | Sahibin təsdiqi ilə |
| (e) | Qeydsiz iş gününü tabeldə «Q» əvəzinə ayrıca kodla yazmaq (məs. «?» — qeyd yoxdur) | Tabel ilə maaş eyni şeyi deyir, «Q» yalnız sübutlu qayıb olur | Sahibin və mühasibin təsdiqi ilə (T-13 forması) |
| (f) | Filial süzgəcli maaşda filialı dəyişən işçini yalnız öz günləri üçün ödəmək | Hal G-dəki ikiqat hesablama aradan qalxır. **Maaş qaydası dəyişir** | Sahibin qərarı. İndiki halda «Hamısı» süzgəci ilə hesablamaq lazımdır |

## 6. Bu PR-da edilən

- `PayrollCalendar.Result.MissingDayRows` sayılır:
  - dövr və əmək müddəti daxilində, bu günə qədər;
  - norma günü, gün qeydi yoxdur;
  - ödənişsiz məzuniyyət deyil, hesab quraşdırılma mərhələsində deyil.
- `PayrollRow.MissingDayRows` və `MissingDayRows` qeydi var. Excel-də sayla, ekranda da sayla göstərilir (`payrollNoteText(code, row)`).
- Testlər: hal A və onboarding istisnası. Frontend: qeydin sayla yazılması.
- Hesablama qaydası, tabelin özü və gecə işi dəyişdirilməyib.
