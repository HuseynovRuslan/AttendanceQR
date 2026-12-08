# DAT-001 — Ayrıca tapıntı: axşam skanı səhər qeydini silir, iş saatı itir

**Status (08.12.2026, inteqrasiya):** **düzəldilib** — sahibin həmin günkü 1-ci bəndi: «Axşam skanı əvvəlki davamiyyət
qeydini və işçinin müraciətini silməsin». 9.1-dəki istiqamət həyata keçirilib:
- səhər **silinmir**, kənara qoyulur (`AttendanceReview.MorningParked`): öz girişi ilə bağlanır (0 saat), sistem ləğvi
  kimi saxlanır (hesablamalar onu silinmiş kimi saymır), axşam gəlişinin vaxtı ilə yoxlama siyahısına düşür;
- gözləyən «çıxışı unutdum» sorğusu qalır və təsdiqlənəndə səhəri iddia olunan çıxışla bərpa edir; işçi kənara
  qoyulmuş səhər üçün sorğu da göndərə bilir;
- audit sətri qeydin id-sini, tarixini və hər iki vaxtı yazır (`StrayMorningParked|record …`);
- admin «Problemlər» → «Yoxlama gözləyən qeydlər»də real çıxışı yazır (DAT-001 qoruyucusu ilə) və ya «Heç nə» seçir.

Plandan fərq: funksiya açarı qoyulmayıb — davranış silməkdən yalnız daha təhlükəsizdir, telefona görünən cavab dəyişmir.
Testlər: `Dat001ScanDeletesEarlierRecordFindingTests`, `Postgres/Dat001ScanDeletesEarlierRecordPgTests`,
`Postgres/ReviewAndVoidConcurrencyPgTests`. Aşağıdakı mətn tapıntının ilkin təsviridir.

## 1. Qısa məzmun

Gecə növbəsində işləyən işçi axşam növbəyə gəlib skan edəndə həmin tarixdə səhərdən açıq qalmış qeyd varsa,
server həmin qeydi **silir** və yerinə axşam girişini yazır. Qayda bir dəfə məqsədli yazılıb: gecəsi artıq
bağlanmış işçinin «təkrar səhər skanı» axşam gəlişini udmasın deyə. Amma qayda səhərin həqiqətən belə təkrar skan
olub-olmadığını yoxlamır. Silinən qeyd bunlardan biri ola bilər:

- həqiqi səhər işi (çıxış vurulmayıb, telefon sönüb);
- admin tərəfindən əl ilə yazılmış səhər;
- işçinin gözləyən «çıxışı unutdum» sorğusu olan səhər.

Hər üç halda həmin səhərin saatları tabeldən və əmək haqqından çıxır. İşçi bunu özü düzəldə bilmir, çünki
düzəliş üçün lazım olan qeyd artıq yoxdur.

## 2. Kodda yeri

- `src/AttendanceQR.Api/Controllers/AttendanceController.cs`, `Scan` axını, «StrayMorningReplaced» bloku (təxminən
  1184–1213-cü sətirlər). Orada `_db.AttendanceRecords.Remove(record)`, sonra audit sətri, sonra yeni giriş yazılır.
- Qərar funksiyası: `NightScanRules.IsEveningArrivalOverStrayDay`
  (`src/AttendanceQR.Application/Common/NightScanRules.cs`).

## 3. Nə vaxt işə düşür

Aşağıdakı şərtlərin **hamısı** ödənməlidir:

1. İşçinin həmin gün üçün növbəsi gecə yarısını keçir və saat 12:00-da və ya ondan gec başlayır. Məsələn:
   18:00–08:00, 20:00–08:00, 21:00–07:00. Gündüz növbəsində olan işçiyə bu qayda heç vaxt toxunmur.
2. Skan növbənin başlama vaxtında və ya ondan sonra edilir (Bakı vaxtı ilə).
3. Həmin tarixdə çıxışı olmayan (açıq) qeyd var və onun girişi saat 12:00-dan əvvəldir.

Bu halda açıq qeyd silinir və axşam skanının vaxtı ilə yeni giriş açılır. Qeydin kim tərəfindən yazıldığı
(`ManualByEmployeeId`), ona bağlı sorğu olub-olmadığı və səhər gecənin bağlanıb-bağlanmadığı yoxlanmır.

## 4. Qaydanın məqsədi və bugünkü vəziyyət

Kodun öz izahı: gecə işçisi növbəsini 06:05-də bağlayıb, 09:35-də bir daha skan edib və bu skan yeni gün açıb.
Axşam 21:30 gəlişi həmin günün «çıxışı» kimi yazılardı: «09:35 → 21:30», yəni evdə yatdığı 12 saat. Bu qayda o
«təkrar səhər skanını» silir.

Sonradan qapıda başqa bir qayda əlavə olunub: `NightScanRules.IsRepeatOfThisMorningsExit`. Gecə həmin səhər artıq
bağlanıbsa, səhər skanı ümumiyyətlə yeni gün açmır və `AlreadyCompleted` ilə rədd edilir. Kodun şərhi də bunu
deyir: «The morning half of this is refused above; this is the belt to that pair of braces». Yerli PostgreSQL
üzərində süni məlumatla aparılan sınaqda bu təsdiqləndi: gecə 20:00 → səhər 06:05 bağlandı, 09:35 skanı
`AlreadyCompleted` aldı.

Deməli, qaydanın nəzərdə tutduğu hal bu gün əsasən qapıda dayandırılır. Silmə qaydası isə indi əsasən nəzərdə
tutmadığı səhərlərə düşür (5-ci bölmə).

## 5. Harada real məlumat itir

| # | Hal | Sübut |
|---|---|---|
| A | **Həqiqi səhər işi açıq qalıb.** Gecə işçisi plan sətri olmadan gündüz növbəsini əvəz edib: 09:00-da giriş vurub, 17:00-da çıxışı unudub. 20:05-də gecəyə gələndə 09:00 qeydi silinir. Nəticədə 09:00–17:00 nə ödənilir, nə də «çıxışı unutdum» ilə tələb edilə bilir. | `Dat001ScanDeletesEarlierRecordFindingTests.Known_issue_a_real_morning_arrival_left_open_is_deleted_by_the_evening_arrival_and_its_hours_are_lost` (real Scan endpoint-i ilə) |
| B | **Admin əl ilə yazdığı səhəri itirir.** Admin «telefonu xarab idi, 09:00-da gəlib» deyə açıq səhər yazıb (`ManualByEmployeeId` dolu). Axşam skanı onu silir. Adminin öz audit sətri («By …, record …: created …») qalır, yəni kimin nə yazdığı bilinir. Lakin silinmə sətri qeydin id-sini çəkmir, ona görə bu iki sətri yalnız əl ilə, işçiyə və tarixə görə uyğunlaşdırmaq olar (6-cı bölmə). | `…Known_issue_a_morning_an_admin_wrote_by_hand_is_deleted_by_the_evening_arrival` |
| C | **İşçinin gözləyən «çıxışı unutdum» sorğusu da silinir.** `MissedCheckoutRequests` cədvəlinin qeydə xarici açarı `ON DELETE CASCADE`-dir (`MissedCheckoutRequestConfiguration`). Bu, yalnız axşam skanı serverə gecikmə ilə çatanda baş verir: sorğu yalnız keçmiş gün üçün qəbul olunur (`NotPastDay`), canlı axşam skanı isə səhəri həmin gün, hər hansı sorğudan əvvəl silir. Ardıcıllıq belədir: 20:05 skanı oflayn edilib və telefonun növbəsində qalıb (məsələn, skan bir neçə işçinin növbə ilə istifadə etdiyi briqada telefonundadır). Ertəsi gün işçi səhər üçün sorğunu öz telefonundan göndərir. Sonra növbədəki skan serverə çatır. Server onu telefonun vaxtı ilə həmin günə yazır (30 günə qədər geriyə etibar edir), səhəri silir və sorğu onunla birlikdə yox olur. Səhəri ödəyə biləcək yeganə sorğu admin onu görmədən itir. | `Postgres/Dat001ScanDeletesEarlierRecordPgTests.Known_issue_the_waiting_forgotten_check_out_of_the_deleted_morning_is_deleted_with_it` (real PostgreSQL; sorğu real endpoint ilə ertəsi gün, axşam skanı oflayn təkrar kimi ondan sonra) |
| D | **Admin səhərin çıxışını silib** («Çıxışı sil»). Qeyd yenidən açıq olur və B halındakı kimi silinir. | Kodun oxunuşundan, ayrıca test edilməyib |
| E | **Gecənin girişi heç yazılmayıb.** Səhər çıxış skanı yeni gün kimi açılıb. Axşam həmin qeyd silinir və gecənin çıxışının davamiyyətdəki yeganə izi itir (audit sətirləri qalır). | Kodun oxunuşundan, ayrıca test edilməyib |

Səhərin itkiyə səbəb olması üçün qeydin **açıq** olması lazımdır. Səhər bloku saat 12:00-dan əvvəl skanla
bağlanıbsa, qeyd qalır və axşam gecəsi onun yanında açılır. Bu sərhəd də testlə bağlanıb:
`…A_morning_that_was_closed_is_never_touched_the_loss_needs_an_open_one`.

## 6. İzlənə bilmə

- Audit sətri sadəcə `CheckInSuccess / "StrayMorningReplaced"`-dir. Orada qeydin id-si, tarixi və vaxtları yoxdur,
  yəni bu sətirdən hansı qeydin silindiyini bilmək olmur. Qeydin öz izləri başqa sətirlərdə qalır, amma heç biri
  silinmə ilə əlaqələndirilmir: əl ilə yazılmış səhər üçün adminin «By …, record …: created …» sətri, skanla yazılmış
  səhər üçün aşağıdakı iki bənd. Onları silinmə sətri ilə yalnız əl ilə, işçiyə və tarixə görə uyğunlaşdırmaq olar.
  Müqayisə üçün: adminin silməsi `"Deleted by …: tarix, vaxtlar"` yazır.
- Səhər skanının öz `CheckInSuccess` sətri auditdə qalır. Lakin onun vaxtı serverin sorğunu emal etdiyi andır:
  oflayn skanda bu, skanın özünün vaxtı deyil, sinxronizasiya vaxtıdır.
- Son 31 gün üçün `ProcessedScans` (skanların təkrar emal kitabı) silinmiş qeydin id-sini və giriş vaxtını
  saxlayır. 31 gündən sonra `DataRetentionJob` (`ProcessedScanDays = 31`) bu sətirləri silir və yalnız audit sətri
  qalır.
- Qeydin selfisi (`CheckInPhotoKey`) bu yolla anbardan silinmir. Adminin silməsi isə onu silir
  (`AdminAttendanceController`, təxminən 935-ci sətir). Şəkil heç bir qeydə bağlı olmadan qalır və
  `PhotoCleanupJob`-un saxlama müddəti bitəndə silinir.

## 7. Təsir

- **Əmək haqqı:** silinən səhərin saatları ödənilmir. Tabeldə yalnız gecə görünür.
- **İşçi özü düzəldə bilmir:** «çıxışı unutdum» qeyd tələb edir, qeyd isə yoxdur (C halında gözləyən sorğu da
  silinib).
- **Bərpa yalnız əl ilədir:** admin günü «Yarat» ilə yenidən yazmalıdır və DAT-001 qoruyucusu onu yoxlayır. Bu yalnız
  kimsə itkini fərq etsə mümkündür.
- **Kimə təsir edir:** yalnız saat 12:00-dan gec başlayan, gecə yarısını keçən növbədə olanlar.
- **Tezlik:** koddan bilinmir. 8-ci bölmədəki yalnız oxuma sorğusu ilə ölçülməlidir.

## 8. Ölçmə — YALNIZ OXUMA

Bu sorğu heç nəyi dəyişmir: tranzaksiya `READ ONLY`-dir və sonda `ROLLBACK` edilir.

- Skan pik saatlarında (07:30–09:30, 17:00–19:00) və deploy zamanı işə salmayın.
- Çıxışda işçi adları var. Yalnız yoxlamanı edəcək şəxslə paylaşın.
- 2-ci sorğu yerli PostgreSQL üzərində real Scan endpoint-i ilə qurulmuş ssenaridə yoxlanılıb: həqiqi səhər işi
  `gece_bu_seher_baglanib = false` ilə göründü.

```sql
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '120s';
SET LOCAL TIME ZONE 'UTC';

-- 1. Audit saxlandığı bütün müddət üzrə: hər şirkətdə, hər ay neçə səhər qeydi skanla silinib.
SELECT t."Name" AS sirket,
       date_trunc('month', a."CreatedAtUtc" AT TIME ZONE 'Asia/Baku')::date AS ay,
       count(*) AS silinen_seher_qeydi
FROM "AuditLogs" a
JOIN "Tenants" t ON t."Id" = a."TenantId"
WHERE a."Reason" = 'StrayMorningReplaced'
GROUP BY 1, 2
ORDER BY 1, 2;

-- 2. Son 31 gün (ProcessedScans-ın saxlanma müddəti): silinmiş səhər girişinin dəqiq vaxtı və həmin səhər gecənin
--    skanla bağlanıb-bağlanmadığı. gece_bu_seher_baglanib = false olan sətirlər qaydanın nəzərdə tutduğu təkrar
--    skan deyil: həqiqi iş saatı və ya yazılmamış gecənin çıxışı itmiş ola bilər. Hər birini əl ilə yoxlayın.
SELECT t."Name" AS sirket, e."FullName" AS isci,
       (p."RecordedAtUtc" AT TIME ZONE 'Asia/Baku')::date AS tarix,
       (p."RecordedAtUtc" AT TIME ZONE 'Asia/Baku')::time(0) AS silinen_giris,
       EXISTS (SELECT 1 FROM "ProcessedScans" o
               WHERE o."TenantId" = p."TenantId" AND o."EmployeeId" = p."EmployeeId" AND o."RecordedAction" = 'CheckOut'
                 AND o."RecordedAtUtc" < p."RecordedAtUtc"
                 AND (o."RecordedAtUtc" AT TIME ZONE 'Asia/Baku')::date = (p."RecordedAtUtc" AT TIME ZONE 'Asia/Baku')::date)
           AS gece_bu_seher_baglanib
FROM "ProcessedScans" p
JOIN "Tenants" t ON t."Id" = p."TenantId"
LEFT JOIN "Employees" e ON e."Id" = p."EmployeeId"
WHERE p."RecordedAction" = 'CheckIn'
  AND p."RecordId" IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM "AttendanceRecords" r WHERE r."Id" = p."RecordId")
  AND EXISTS (SELECT 1 FROM "AuditLogs" a
              WHERE a."TenantId" = p."TenantId" AND a."EmployeeId" = p."EmployeeId" AND a."Reason" = 'StrayMorningReplaced'
                AND a."CreatedAtUtc" > p."RecordedAtUtc"
                AND (a."CreatedAtUtc" AT TIME ZONE 'Asia/Baku')::date = (p."RecordedAtUtc" AT TIME ZONE 'Asia/Baku')::date)
ORDER BY tarix DESC, isci;

ROLLBACK;
```

Məhdudiyyətlər:

- `ProcessedScans` sətri yalnız `clientScanId` göndərən tətbiq versiyalarında yazılır.
- 2-ci sorğu silinmiş qeydi audit sətri ilə eyni yerli tarixə görə uyğunlaşdırır. Oflayn sinxronlaşmış axşam
  skanı başqa gündə emal olunubsa, həmin hal bu sorğuda görünməyə bilər.

## 9. Düzəlişin istiqaməti (tövsiyə, qərar sahibindir)

**Əsas prinsip:** skan heç vaxt qeyd silmir. Ən çox qeydi istifadə etməmək qərarına gələ bilər.

### 9.1. Silmək yerinə «kənara qoymaq»

Səhər qeydi saxlanır və aşağıdakılar edilir:

1. Qeyd öz girişi ilə bağlanır (0 saat). Bu gün də olduğu kimi avtomatik ödənilmir.
2. Qeyd «yoxlanmalı» kimi işarələnir, məsələn yeni nullable sütun `ReviewReason = 'MorningLeftOpen'` və
   `ParkedAtUtc`. Daha yaxşı variant: bu bölmə ilə 28 saat planının
   ([dat-001-skan-28-saat-plani.md](dat-001-skan-28-saat-plani.md)) ortaq istifadə edəcəyi bir yoxlama cədvəli.
3. Qeyd adminin «Çıxışı unudulan günlər» (`/admin/open-records`) və ya yoxlama ekranında girişi və axşam skanının vaxtı ilə görünür.
4. Admin real çıxışı yazır (DAT-001 qoruyucusu yoxlayır). Qeyd həqiqətən təkrar skan idisə, onu səbəb yazaraq silir.

Qeydin bu cür kənara qoyulmasının səbəbləri və şərtləri:

- **Niyə açıq saxlanmır:** `IX_AttendanceRecords_OneOpenPerDay` unikal indeksi bir işçiyə bir tarixdə yalnız bir açıq
  qeyd icazə verir, gecənin gəlişinə isə o yer lazımdır. İndeksi dəyişmək də mümkündür (filtrə
  `AND "ParkedAtUtc" IS NULL` əlavə etmək). Lakin onda «bugünkü açıq qeyd»i axtaran hər sorğu yenidən yazılmalıdır.
  Bu, daha geniş dəyişiklikdir.
- **Niyə axşam vaxtı ilə bağlanmır:** bu, qaydanın düzəltmək üçün yazıldığı xətanın özüdür (yatılan saatlar ödənərdi).
- **Gecənin girişi eyni skanda açılmalıdır.** Bu gün silmədən sonra olduğu kimi, `CheckInAsync` birbaşa çağırılmalıdır.
  O vaxtkı `MayOpenNightAfterMorningBlock` qaydası ikinci bloku yalnız 12:00-dan əvvəl bağlanmış səhər blokundan sonra
  açırdı, 12:00-dan sonra bağlanmış səhər bloku isə axşam gəlişini `AlreadyCompleted` ilə rədd etdirirdi. *(08.12.2026, 2-ci
  tur: sahibin göstərişi ilə düzəldildi — `MayOpenNightAfterMorningBlocks` bağlanma saatına baxmır, günün bütün blokları səhər
  başlayıb bağlanıbsa, gecəni açır; `/me/today` da eyni qaydanı soruşur. Test:
  `…A_morning_closed_after_noon_no_longer_turns_the_evening_arrival_away`.)*
- **Gözləyən «çıxışı unutdum» təsdiqlənə bilməlidir.** Bu gün `AdminMissedCheckoutController.Approve` çıxışı yalnız açıq
  qeydə yazır. Kənara qoyulmuş qeydi də qəbul etməli və tələb olunan vaxtı DAT-001 qoruyucusu ilə yazmalıdır.

### 9.2. Əlavə qaydalar

1. Əl ilə yazılmış (`ManualByEmployeeId` dolu) və ya gözləyən sorğusu olan qeyd heç vaxt «təkrar skan» sayılmır,
   həmişə kənara qoyulur.
2. Audit sətri qeydin id-sini, tarixini və hər iki vaxtı yazır (`SelfCorrection.Times`), adminin sətirləri kimi.

### 9.3. Yayım

- Funksiya açarı arxasında. Compose faylının `environment:` blokunda da adlandırılmalıdır, çünki `.env`-dəki dəyər
  tək başına heç yerə çatmır.
- Miqrasiya əlavə xarakterlidir (nullable sütunlar).
- Bu sənəddəki xarakterizasiya testləri ardıcıl olaraq qırmızıya çevrilir və yeni davranışa görə yenidən yazılır. Bunlara
  əlavə olunur: iddia sorğusu və unikal indeks üçün PG testləri, oflayn ardıcıllıq testləri.
- Əvvəl staging (test.qrlog.az), sonra production. Production deploy-u 07:30–09:30 və 17:00–19:00 aralığından kənarda.

### 9.4. Tövsiyə edilməyən alternativ

Silməyə davam edib qeydin surətini arxiv cədvəlinə köçürmək. Bu halda saatlar yenə kimsə fərq edənə qədər əmək
haqqından çıxır.

## 10. Bu PR-da nə edildi

- Davranış dəyişdirilmədi.
- Tapıntını sübut edən xarakterizasiya testləri əlavə olundu. Testlər «KNOWN ISSUE» kimi adlandırılıb və bugünkü
  davranışı bağlayır. Düzəliş gələndə qəsdən qırmızıya çevriləcək və yenidən yazılacaqlar:
  - `tests/AttendanceQR.Application.Tests/Dat001ScanDeletesEarlierRecordFindingTests.cs` (4 test, real Scan endpoint-i ilə);
  - `tests/AttendanceQR.Application.Tests/Postgres/Dat001ScanDeletesEarlierRecordPgTests.cs` (1 test, real PostgreSQL).
- Silmə skanın öz şəxs kilidi altında baş verir. Bu PR-da əl ilə edilən bütün davamiyyət yazmaları da həmin kilidi
  tutur (`ManualTimeGuard.LockPersonAsync`). Ona görə adminin eyni şəxs üçün eyni anda yazdığı səhər axşam skanı ilə
  qarışmır: biri digərini gözləyir. Bu, tapıntını düzəltmir, sadəcə yarış vəziyyətini aradan qaldırır.
