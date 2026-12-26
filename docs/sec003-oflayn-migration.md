# SEC-003 — `OfflineScanTimes` miqrasiyasının təhlükəsiz tətbiqi və geri qaytarılması

Miqrasiya: `20261207123615_OfflineScanTimes`. Sxemi yalnız genişləndirir (additive):

- `AttendanceRecords` cədvəlinə 6 yeni sütun əlavə olunur. Hamısı ya nullable-dır, ya da `NOT NULL DEFAULT 0`.
- 2 yeni indeks yaradılır:
  - `IX_ProcessedScans_Employee_ProcessedAt`;
  - qismən indeks `IX_AttendanceRecords_OfflineToReview`.

Miqrasiya kilid üçün ən çox 5 saniyə gözləyir. Kilidi ala bilməsə, bütövlükdə imtina edir və heç nə yarımçıq qalmır.

Bu hədd əvvəlcə miqrasiyanın içində `migrationBuilder.Sql("SET LOCAL lock_timeout = '5s'")` sətri ilə qoyulmuşdu. Release köməkçisi (`ops/prod-release.sh`) xam SQL-i haqlı olaraq «additiv deyil» sayır və avtomatik buraxılışı dayandırardı. İnteqrasiyada hədd açılışda miqrasiyanı işlədən yerə köçürüldü (`StartupMigrations`, bütün miqrasiyalar üçün 5 saniyə). Miqrasiya faylı indi yalnız `AddColumn` və `CreateIndex`-dən ibarətdir. Köməkçinin yoxlaması dəyişməyib və onu qəbul edir.

## Nə kilidlənir

Hamısı bir tranzaksiyadadır və kilidlər `COMMIT`-ə qədər saxlanılır. Ölçmə `pg_locks` ilə aparılıb:

| Cədvəl | Kilid | Nəyi bloklayır |
|---|---|---|
| `AttendanceRecords` | `AccessExclusiveLock` (ALTER TABLE) | hər şeyi, oxumaq da daxil |
| `AttendanceRecords` | `ShareLock` (CREATE INDEX) | yazmağı |
| `ProcessedScans` | `ShareLock` (CREATE INDEX) | yazmağı (skan jurnalı) |

## Ölçmə

Ölçmə yerli PostgreSQL 16-da (4 CPU) sintetik məlumatla aparılıb. Production-a qoşulmayıb.

Üsul:
1. Sxem `dotnet ef migrations script 0 20261204140126_ScanLedgerResult` ilə qurulur.
2. Cədvəllər `generate_series` ilə doldurulur.
3. `dotnet ef migrations script 20261204140126_ScanLedgerResult 20261207123615_OfflineScanTimes` işlədilir.
4. Miqrasiya işləyərkən paralel olaraq iki yoxlama gedir: bir oxuma və bir `ProcessedScans` insert. Hər biri 20 ms-dən bir göndərilir. Cədvəldə onların ən uzun gözləmə vaxtı göstərilir.

| Həcm (AttendanceRecords / ProcessedScans) | Rejim | Miqrasiya | Oxuma, ən çox | Skan yazısı, ən çox |
|---|---|---|---|---|
| 50 min sətir, 18 MB / 20 min (production-dan ~2 dəfə çox) | EF (bir tranzaksiya) | **81 ms** | 23 ms | 25 ms |
| 500 min, 199 MB / 200 min | EF | 296 ms | 241 ms | 236 ms |
| 500 min | `CONCURRENTLY` | 517 ms | 5 ms | 143 ms |
| 2,5 mln, 1 GB / 1 mln (~50 dəfə çox) | EF | 1 499 ms | 1 439 ms | 1 428 ms |
| 2,5 mln | `CONCURRENTLY` | 2 015 ms | 8 ms | 48 ms |

Qismən indeks deploy anında boş qurulur: köhnə qeydlərin hamısında bayraq `0`-dır. Ona görə əsas vaxtı cədvəli bir dəfə oxumaq aparır.

**Real risk indeksin qurulması deyil, kilid növbəsidir.**
- Cədvəli uzun müddət oxuyan bir sorğu (uzun hesabat, `pg_dump`) varsa, `ALTER TABLE` onun bitməsini gözləyir.
- Bu vaxt ərzində sonra gələn bütün sorğular `ALTER`-in arxasında növbəyə düzülür.
- Ölçmə: 4 saniyəlik oxuyucu ilə adi `SELECT` 3 056 ms gözlədi.
- `lock_timeout = 1s` qoyulanda miqrasiya 1 047 ms-dən sonra bütövlükdə imtina etdi və növbədəki `SELECT` cəmi 544 ms gözlədi. Bundan sonra `__EFMigrationsHistory`-də sətir yox idi, sütun da əlavə olunmamışdı.

## Nəticə

Production-un həcmində (~114 işçi) kilid təxminən 0,1 saniyə saxlanılır. Bundan başqa, deploy zamanı backend konteyneri onsuz da yenidən başladılır və miqrasiya trafik qəbul etməzdən əvvəl tətbiq olunur. Ona görə `CONCURRENTLY`-ə ehtiyac yoxdur.

Bir tranzaksiyalı EF miqrasiyası saxlanılıb, çünki o atomikdir: ya hamısı tətbiq olunur, ya heç nə. `CONCURRENTLY` isə tranzaksiyadan kənarda işləyir və uğursuz olsa, yarımçıq `INVALID` indeks qoya bilər. Cədvəllər 50 dəfə böyüsə də kilid ~1,5 saniyədir.

## Deploy planı

1. **Vaxt:**
   - 07:30–09:30 və 17:00–19:00 olmaz (skan pikləri).
   - **03:00–03:45 də olmaz**, çünki gecə `backup.sh` 03:15-də (`15 23 * * *` UTC) `pg_dump` işlədir və `ALTER` onun bitməsini gözləyərdi.
2. **Əvvəlcədən yoxlama:** bazada uzun tranzaksiya olmamalıdır.
   ```sql
   SELECT pid, now() - xact_start AS age, state, left(query, 80)
   FROM pg_stat_activity
   WHERE datname = current_database() AND xact_start < now() - interval '30 seconds';
   ```
   Nəticə boş olmalıdır.
3. `ops/deploy-prod.sh` adi qaydada işlədilir. O, əvvəlcə təhlükəsizlik dump-ı götürür. Miqrasiya backend başlayanda tətbiq olunur.
4. **Yoxlama:**
   - `/health` cavab verir.
   - `SELECT "MigrationId" FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261207123615_OfflineScanTimes';` sorğusu bir sətir qaytarır. Ən son miqrasiyaya baxmayın: təhlükəsizlik Faza 0 inteqrasiyasında (`integration/security-phase-0`) ondan sonra `20261207134714_AddEmploymentDates` (#95) gəlir, ən sonuncu odur.
   - Hər iki indeks `pg_indexes`-dədir.
5. **`lock_timeout` işə düşərsə:** backend log-unda `canceling statement due to lock timeout` görünür. Startup dövrü 10 dəfə, 3 saniyə fasilə ilə yenidən cəhd edir. Mane olan sorğu bitəndə miqrasiya keçir. Bitməzsə, `deploy-prod.sh` köhnə koda qayıdır, baza isə dəyişməz qalır.

## Geri qaytarma (rollback) planı

**Birinci addım: yalnız kodu geri qaytarmaq** (`deploy-prod.sh`-in avtomatik rollback-i və ya əvvəlki commit-i deploy etmək). Bu, təhlükəsizdir:

- Köhnə kod yeni sütunları tanımır, onları oxumur və onlara yazmır.
- Köhnə kodun `INSERT`-i yeni sütunları adlandırmır, ona görə `DEFAULT 0` / `NULL` düşür. Bu, yoxlanılıb: insert-dən sonra `0|0|t`.
- Bazaya toxunmağa ehtiyac yoxdur.

Diqqət: köhnə kod işlədiyi müddətdə gələn oflayn skanlar işarələnmir. Bu zaman serverin qəbul vaxtı da yazılmır.

**Bazanı geri qaytarmaq** yalnız sütunlar özü problem yaradırsa lazımdır. Təhlükəsizlik Faza 0 inteqrasiyası ilə birlikdə buraxılanda qayda belədir (10.12.2026):
- geri qaytarma yalnız kodla aparılır, `Down()` işlədilmir;
- saxlanılmış skanlar və yeni məlumatlar silinmir;
- aşağıdakı addım yalnız fövqəladə hal üçündür, sahibin yazılı razılığı ilə və ayrıca dump götürüldükdən sonra.

- Down miqrasiyası da `lock_timeout = 5s` ilə bir tranzaksiyadır. Yalnız bu miqrasiyanın öz geri qaytarma skriptini çıxarıb tətbiq edin:
  ```
  dotnet ef migrations script 20261207123615_OfflineScanTimes 20261207114639_AddSiteVisits
  ```
  Hədəf bu miqrasiyadan əvvəlki miqrasiyadır. main ilə birləşmədən sonra (11.12.2026) o, `20261207114639_AddSiteVisits`-dir:
  `ScanLedgerResult` ilə `OfflineScanTimes` arasına main-in `AddTenantEnabledFeatures`, `AddHourlyLeave` və `AddSiteVisits`
  miqrasiyaları düşür, köhnə hədəf onları da geri qaytarardı. Skriptdə `OfflineScanTimes`-dan başqa miqrasiya görünürsə, işlətməyin.
- **`dotnet ef database update …` işlətməyin.** İnteqrasiyada bu miqrasiyadan sonra
  `20261207134714_AddEmploymentDates` (#95) gəlir, ondan əvvəl isə main-in yuxarıdakı üç miqrasiyası. `database update` onu da geri qaytarır və `Employees.HireDate` /
  `Employees.TerminationDate` sütunlarını, yəni daxil edilmiş bütün işə qəbul və işdən çıxma tarixlərini silir. Yuxarıdakı
  skript isə yalnız `OfflineScanTimes`-ı geri qaytarır. Yeni kod yenidən deploy olunanda EF onu təkrar tətbiq edir.
- Bu, 2 indeksi və 6 sütunu silir, tarixçədən də sətri silir.
- **Məlumat itir:** serverin qəbul vaxtları, şübhə bayraqları və «Yoxlanıldı» qeydləri. Audit jurnalındakı `OfflineScanSuspicious` (46) sətirləri qalır.
- Ona görə əvvəlcə deploy dump-ını saxlayın.
- Up → Down → Up ardıcıllığı scratch bazada yoxlanılıb.

**Cədvəllər nə vaxtsa çox böyüyərsə** (onlarla milyon sətir), növbəti oxşar indeks ayrıca miqrasiyada yaradılmalıdır:
```csharp
migrationBuilder.Sql("DROP INDEX CONCURRENTLY IF EXISTS ...", suppressTransaction: true);
migrationBuilder.Sql("CREATE INDEX CONCURRENTLY ...", suppressTransaction: true);
```
Uğursuzluqdan sonra `INVALID` indeks qalmasın deyə, əvvəlcə `DROP` gəlir.
