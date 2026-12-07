-- DAT-001 — davamiyyətdə qeyri-real iş müddətləri: YALNIZ OXUMA hesabatı.
--
-- Nə edir: mövcud qeydlərdə DAT-001 qaydalarını (ManualTimeRules / ManualTimeGuard) pozan sətirləri TAPIR və
-- göstərir. Heç nəyi dəyişmir, silmir, yenidən hesablamır. Bütün sorğular READ ONLY tranzaksiyanın içindədir —
-- PostgreSQL özü hər hansı yazmanı rədd edər — və sonda ROLLBACK edilir.
--
-- Nə ilə işə salmaq (nümunə; əvvəlcə bekap/replika üzərində sınayın):
--   psql "$DATABASE_URL" -v ON_ERROR_STOP=1 -f ops/sql/dat-001-implausible-attendance.sql
--
-- Çıxış İŞÇİ ADLARI daxil olmaqla şəxsi məlumatdır: yalnız düzəlişi edəcək şəxslə paylaşın.
-- Düzəliş əl ilədir: admin paneldə qeydi «Redaktə» ilə (səbəb yazaraq — audit sətri yaranır) düzəldin, sonra həmin
-- tarix üçün xülasəni yeniləyin (/api/admin/attendance/recompute). SQL ilə UPDATE ETMƏYİN: audit izi qalmır.
--
-- Hədlər (kodla eyni):
--   * bir qeyd (giriş→çıxış) ≤ 24 saat                                  — ManualTimeRules.MaxSpanHours
--   * giriş qeydin tarixinə aiddir: [tarix−1 gün 12:00, tarix+1 gün 12:00) Bakı vaxtı — ManualTimeRules.CheckInWindowUtc
--   * eyni işçinin iki (ləğv edilməmiş) qeydi üst-üstə düşmür              — ManualTimeGuard
--   * bir günün qeydləri cəmi ≤ 24 saat                                    — ManualTimeRules.MaxDayHours
-- Ləğv edilmiş («saxta giriş», VoidedAtUtc dolu) qeydlər heç bir hesabda sayılmır və burada da nəzərə alınmır.

BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '120s';
SET LOCAL TIME ZONE 'UTC';

-- 0. Xülasə: hər şirkət üzrə hər növdən neçə sətir var.
WITH r AS (
    SELECT a.*, a."CheckInAtUtc" AT TIME ZONE 'Asia/Baku' AS in_local
    FROM "AttendanceRecords" a
    WHERE a."VoidedAtUtc" IS NULL
)
SELECT t."Name" AS sirket,
       count(*) FILTER (WHERE r."CheckOutAtUtc" - r."CheckInAtUtc" > interval '24 hours') AS "A_24_saatdan_uzun",
       count(*) FILTER (WHERE r."CheckInAtUtc" IS NOT NULL
                          AND (r.in_local <  r."AttendanceDate"::timestamp - interval '12 hours'
                            OR r.in_local >= r."AttendanceDate"::timestamp + interval '36 hours')) AS "B_giris_basqa_gunde",
       count(*) FILTER (WHERE r."ManualByEmployeeId" IS NOT NULL) AS "elle_yazilmis_cemi"
FROM r
JOIN "Tenants" t ON t."Id" = r."TenantId"
GROUP BY t."Name"
ORDER BY t."Name";

-- A. Bir qeyd 24 saatdan uzundur (72–120 saatlıq sətirlər buradadır). «elle_yazan» doludursa, vaxtı əl ilə yazılıb;
--    «son_audit» o qeydə aid son admin düzəlişi sətridir (kim, nə vaxt, səbəb).
SELECT t."Name"                                                   AS sirket,
       e."FullName"                                               AS isci,
       a."Id"                                                     AS qeyd_id,
       a."AttendanceDate"                                         AS tarix,
       a."CheckInAtUtc"  AT TIME ZONE 'Asia/Baku'                 AS giris_baki,
       a."CheckOutAtUtc" AT TIME ZONE 'Asia/Baku'                 AS cixis_baki,
       round(extract(epoch FROM a."CheckOutAtUtc" - a."CheckInAtUtc") / 3600.0, 2) AS saat,
       a."ManualByEmployeeId"                                     AS elle_yazan,
       a."ClosedByFieldVisitId"                                   AS sahe_ziyareti_ile_baglanib,
       a."WasOffline"                                             AS oflayn,
       (SELECT al."CreatedAtUtc" || ' | ' || al."Reason"
          FROM "AuditLogs" al
         WHERE al."EmployeeId" = a."EmployeeId"
           AND al."Reason" LIKE '%' || a."Id"::text || '%'
         ORDER BY al."CreatedAtUtc" DESC
         LIMIT 1)                                                 AS son_audit
FROM "AttendanceRecords" a
JOIN "Employees" e ON e."Id" = a."EmployeeId"
JOIN "Tenants"   t ON t."Id" = a."TenantId"
WHERE a."VoidedAtUtc" IS NULL
  AND a."CheckOutAtUtc" - a."CheckInAtUtc" > interval '24 hours'
ORDER BY saat DESC, t."Name", e."FullName";

-- B. Giriş vaxtı qeydin gününə aid deyil (qeyd başqa günün işini daşıyır). Bakı vaxtı ilə pəncərə:
--    [tarix−1 gün 12:00, tarix+1 gün 12:00). Skan heç vaxt belə sətir yaratmır; adətən əl ilə yanlış tarix yazılıb.
SELECT t."Name"                                   AS sirket,
       e."FullName"                               AS isci,
       a."Id"                                     AS qeyd_id,
       a."AttendanceDate"                         AS tarix,
       a."CheckInAtUtc"  AT TIME ZONE 'Asia/Baku' AS giris_baki,
       a."CheckOutAtUtc" AT TIME ZONE 'Asia/Baku' AS cixis_baki,
       a."ManualByEmployeeId"                     AS elle_yazan
FROM "AttendanceRecords" a
JOIN "Employees" e ON e."Id" = a."EmployeeId"
JOIN "Tenants"   t ON t."Id" = a."TenantId"
WHERE a."VoidedAtUtc" IS NULL
  AND a."CheckInAtUtc" IS NOT NULL
  AND ((a."CheckInAtUtc" AT TIME ZONE 'Asia/Baku') <  a."AttendanceDate"::timestamp - interval '12 hours'
    OR (a."CheckInAtUtc" AT TIME ZONE 'Asia/Baku') >= a."AttendanceDate"::timestamp + interval '36 hours')
ORDER BY t."Name", e."FullName", a."AttendanceDate";

-- C. Eyni işçinin iki qeydi üst-üstə düşür — eyni saatlar iki dəfə ödənir (hər cüt bir dəfə göstərilir).
SELECT t."Name"                                        AS sirket,
       e."FullName"                                    AS isci,
       x."Id"                                          AS qeyd_1,
       x."AttendanceDate"                              AS tarix_1,
       x."CheckInAtUtc"  AT TIME ZONE 'Asia/Baku'      AS giris_1,
       x."CheckOutAtUtc" AT TIME ZONE 'Asia/Baku'      AS cixis_1,
       y."Id"                                          AS qeyd_2,
       y."AttendanceDate"                              AS tarix_2,
       y."CheckInAtUtc"  AT TIME ZONE 'Asia/Baku'      AS giris_2,
       y."CheckOutAtUtc" AT TIME ZONE 'Asia/Baku'      AS cixis_2,
       round(extract(epoch FROM LEAST(x."CheckOutAtUtc", y."CheckOutAtUtc")
                              - GREATEST(x."CheckInAtUtc", y."CheckInAtUtc")) / 3600.0, 2) AS ust_uste_saat
FROM "AttendanceRecords" x
JOIN "AttendanceRecords" y
  ON y."EmployeeId" = x."EmployeeId"
 AND y."Id" > x."Id"
 AND y."VoidedAtUtc" IS NULL
 AND y."CheckInAtUtc" IS NOT NULL AND y."CheckOutAtUtc" IS NOT NULL
 AND y."CheckInAtUtc" < x."CheckOutAtUtc"
 AND x."CheckInAtUtc" < y."CheckOutAtUtc"
JOIN "Employees" e ON e."Id" = x."EmployeeId"
JOIN "Tenants"   t ON t."Id" = x."TenantId"
WHERE x."VoidedAtUtc" IS NULL
  AND x."CheckInAtUtc" IS NOT NULL AND x."CheckOutAtUtc" IS NOT NULL
ORDER BY ust_uste_saat DESC, t."Name", e."FullName";

-- D. Bir günün BİRDƏN ÇOX bağlı qeydi cəmi 24 saatdan çoxdur (bölünmüş növbə, sərbəst qrafikin bir neçə sessiyası).
--    Tək uzun qeyd A-dadır. Sadə cəmdir — üst-üstə düşən hissə C-də ayrıca görünür.
SELECT t."Name"                                                            AS sirket,
       e."FullName"                                                        AS isci,
       a."AttendanceDate"                                                  AS tarix,
       count(*)                                                            AS qeyd_sayi,
       round(sum(extract(epoch FROM a."CheckOutAtUtc" - a."CheckInAtUtc")) / 3600.0, 2) AS cem_saat
FROM "AttendanceRecords" a
JOIN "Employees" e ON e."Id" = a."EmployeeId"
JOIN "Tenants"   t ON t."Id" = a."TenantId"
WHERE a."VoidedAtUtc" IS NULL
  AND a."CheckInAtUtc" IS NOT NULL AND a."CheckOutAtUtc" IS NOT NULL
GROUP BY t."Name", e."FullName", a."EmployeeId", a."AttendanceDate"
HAVING count(*) > 1
   AND sum(a."CheckOutAtUtc" - a."CheckInAtUtc") > interval '24 hours'
ORDER BY cem_saat DESC;

-- E. Saxlanmış gündəlik xülasələr (tabel və əməkhaqqı bunu oxuyur) 24 saatdan çox göstərir. Qeyd düzəldiləndən
--    sonra bu sətirlər yalnız yenidən hesablama ilə düzəlir — siyahı nəyin yenidən hesablanmalı olduğunu göstərir.
SELECT t."Name"                          AS sirket,
       e."FullName"                      AS isci,
       s."SummaryDate"                   AS tarix,
       s."WorkedMinutes"                 AS deqiqe,
       round(s."WorkedMinutes" / 60.0, 2) AS saat
FROM "DailySummaries" s
JOIN "Employees" e ON e."Id" = s."EmployeeId"
JOIN "Tenants"   t ON t."Id" = s."TenantId"
WHERE s."WorkedMinutes" > 24 * 60
ORDER BY s."WorkedMinutes" DESC;

-- F. Sahə ziyarətləri 24 saatdan uzundur (admin «Çıxışı bağla»-nı köhnə ziyarətdə «indi» ilə basıb).
SELECT t."Name"                                   AS sirket,
       e."FullName"                               AS isci,
       v."Id"                                     AS ziyaret_id,
       v."VisitDate"                              AS tarix,
       v."CheckInAtUtc"  AT TIME ZONE 'Asia/Baku' AS giris_baki,
       v."CheckOutAtUtc" AT TIME ZONE 'Asia/Baku' AS cixis_baki,
       round(extract(epoch FROM v."CheckOutAtUtc" - v."CheckInAtUtc") / 3600.0, 2) AS saat
FROM "FieldVisits" v
JOIN "Employees" e ON e."Id" = v."EmployeeId"
JOIN "Tenants"   t ON t."Id" = v."TenantId"
WHERE v."Status" <> 3 -- 3 = Cancelled
  AND v."CheckOutAtUtc" - v."CheckInAtUtc" > interval '24 hours'
ORDER BY saat DESC;

-- G. Gözləyən sorğular — təsdiqlənsəydi 24 saatdan uzun gün yaradardı (yeni qayda onları təsdiqdə rədd edir):
--    unudulmuş çıxış tələbləri (Status 0 = Pending) və təsdiq gözləyən öz düzəlişləri.
SELECT 'Unudulmuş çıxış'                                  AS nov,
       t."Name"                                          AS sirket,
       e."FullName"                                      AS isci,
       m."AttendanceDate"                                AS tarix,
       a."CheckInAtUtc"            AT TIME ZONE 'Asia/Baku' AS giris_baki,
       m."RequestedCheckOutAtUtc"  AT TIME ZONE 'Asia/Baku' AS istenen_cixis_baki,
       round(extract(epoch FROM m."RequestedCheckOutAtUtc" - a."CheckInAtUtc") / 3600.0, 2) AS saat
FROM "MissedCheckoutRequests" m
JOIN "AttendanceRecords" a ON a."Id" = m."AttendanceRecordId"
JOIN "Employees" e ON e."Id" = m."EmployeeId"
JOIN "Tenants"   t ON t."Id" = m."TenantId"
WHERE m."Status" = 0
  AND m."RequestedCheckOutAtUtc" - a."CheckInAtUtc" > interval '24 hours'
UNION ALL
SELECT 'Öz düzəlişi (təsdiq gözləyir)',
       t."Name", e."FullName", c."AttendanceDate",
       c."CheckInAfterUtc"  AT TIME ZONE 'Asia/Baku',
       c."CheckOutAfterUtc" AT TIME ZONE 'Asia/Baku',
       round(extract(epoch FROM c."CheckOutAfterUtc" - c."CheckInAfterUtc") / 3600.0, 2)
FROM "AttendanceSelfCorrections" c
JOIN "Employees" e ON e."Id" = c."EmployeeId"
JOIN "Tenants"   t ON t."Id" = c."TenantId"
WHERE c."AwaitsApproval"
  AND NOT EXISTS (SELECT 1 FROM "AttendanceSelfCorrections" d WHERE d."DecisionForId" = c."Id")
  AND c."CheckOutAfterUtc" - c."CheckInAfterUtc" > interval '24 hours'
ORDER BY saat DESC;

ROLLBACK;
