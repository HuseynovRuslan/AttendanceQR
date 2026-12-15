# DAT-001 — Skanla 28 saatdan uzun qeyd: təhlükəsiz həll planı

**Status (08.12.2026, inteqrasiya):** **həyata keçirilib** — sahibin həmin günkü 3-cü bəndi: «Qanuni 24 saatlıq növbələr
və gecikmiş çıxışlar düzgün işləsin. Şübhəli skanlar itirilmədən yoxlamaya göndərilsin.»
- 5-ci bölmənin E dizaynı: 28 saatdan uzun bağlanacaq qeydi skan bağlamır; skanın vaxtı qeydin yanında saxlanır
  (`AttendanceReview.CheckOutDeferred`, `ProposedCheckOutAtUtc`), telefon `CheckOutDeferred` (200) alır, ledger təkrara eyni
  cavabı verir; bu gün səhər növbəsi varsa skan bugünkü gəlişdir. Bir nöqtədə — `CheckOutAsync`.
- Plandan **əlavə** (28 saat təhlilinin F1 tapıntısı): 12:00-dan sonra dünənki açıq gecə qeydinin üstünə düşən skan
  (`NightScanRules.ReadAfterNoonOverOpenNight`): bu günün öz növbəsi onu tələb edirsə gəlişdir; planlı bitmədən sonra
  4 saatlıq təhvil pəncərəsindədirsə həmin növbənin çıxışıdır (14:00–13:59 kimi 24 saatlıq növbələr artıq düzgün bağlanır);
  əks halda yoxlamaya gedir — fantom gəliş açılmır.
- Plandan fərq: funksiya açarı qoyulmayıb. Android tətbiqi veb tətbiqi serverdən yükləyir (`capacitor.config.ts`), ona görə
  yeni cavabı tanıyan ekran backend ilə eyni deploy-da gəlir; köhnə keşlənmiş JS-də oflayn növbə 200 cavabını «göndərildi»
  kimi arxivləyir, yəni skan itmir.
- Testlər: `LongStretchScanTests`, `AfterNoonOverOpenNightRuleTests`, `MyTodayCarriedOverTests`,
  `Postgres/ReviewAndVoidConcurrencyPgTests`, `scanPageNight.component.test.tsx`, `attendanceReview.component.test.tsx`.

**Status:** plan (sahibin 08.12.2026 tarixli 5-ci bəndi). Bu mövzu üzrə PR #96-da kod dəyişikliyi **yoxdur**; skanın
davranışı olduğu kimi qalır. Sahibin tələbi dəyişməz şərtdir: **real giriş və çıxış sorğuları itirilməməlidir.**

## 1. Problem

PR #96 əl ilə yazılan hər yolu 28 saatla məhdudlaşdırır. Bu yollar redaktə, «Yarat», toplu bağlama, «çıxışı unutdum»
təsdiqi, öz düzəlişinin təsdiqi, ləğvin bərpası və sahə ziyarətinin bağlanmasıdır (işçinin öz sahə çıxışı da, adminin
əl ilə bağlaması da). Hədd `ManualTimeRules.MaxSpanHours` = 24 saatlıq növbə + 4 saat təhvildir.

Skanın öz çıxışı isə uzunluğu yoxlamır. Skanın sayılan (ləğv edilməmiş) qeydi bağladığı yeganə yer
`AttendanceController.CheckOutAsync`-dir. O, `record.CheckOutAtUtc = nowUtc` yazır və müddətə baxmır.

## 2. Skan harada 28 saatdan uzun qeyd yarada bilər (koddan)

| Yol | Ən uzun müddət | Qeyd |
|---|---|---|
| **Gecə bağlama qolu.** Səhər skanı (12:00-dan əvvəl), bu gün üçün qeyd yoxdur və **dünənki** növbə səhərə keçir (`CrossesIntoNextMorningOn`). Skan dünənki açıq qeydi `CheckOutAsync` ilə bağlayır | ~36 saat (dünən 00:00 giriş → bu gün 11:59) | **Əsas mənbə.** Məsələn, dünən 02:30-da açılmış və bağlanmamış qeyd bu gün 07:00-da 28,5 saatla bağlanır |
| **Gündüz yolu.** Bugünkü açıq qeydi bu günün skanı bağlayır | < 24 saat | Skanın açdığı qeydin girişi həmişə həmin tarixdədir. Yalnız köhnə və ya əl ilə yazılmış, girişi əvvəlki gündə olan açıq qeyd bunu aşa bilər. DAT-001 belə yeni açıq qeydləri artıq rədd edir, köhnələri `ops/sql/dat-001-implausible-attendance.sql`-in B bölməsi tapır |
| **Elastik qrafik** | < 24 saat | `FlexibleScanRules`. Əvvəlki gündən açılmış sessiyanı skan yalnız 16 saata qədər bağlayır (`MaxSessionHours`). Daha uzununu **bağlamır**, açıq saxlayır və yeni sessiya açır. Bu, aşağıdakı həll üçün mövcud presedentdir. Həmin gün açılmış sessiya üçün isə 12 saatdan sonra işçidən soruşulur. O «bağla» cavabını verərsə, sessiya uzunluğundan asılı olmayaraq bağlanır, amma gün daxilində qaldığı üçün 24 saatdan qısadır. Oflayn təkrar cavab verə bilmir və rədd edilir |
| **İşçinin sahə çıxışı** poster gününü bağlayır | ≤ 28 saat | DAT-001 (`FieldVisitController.TryCloseOpenAttendanceAsync`): daha uzundursa, gün açıq qalır |
| **Oflayn skan** | yuxarıdakılarla eyni | Telefonun öz vaxtı ilə, 30 günədək geriyə (`OfflineTrustWindowHours`) eyni qollardan keçir. Uzunluğa əlavə risk yoxdur. Telefon saatı səhvdirsə, skan yanlış günə düşə bilər. Bu mövzu #93-ün (SEC-003) sahəsidir |

## 3. Əvvəl ölçmək (yalnız oxuma)

`ops/sql/dat-001-implausible-attendance.sql`-in A bölməsi 28 saatdan uzun qeydləri göstərir. «elle_yazan» sütunu
boş olanlar skanla (və ya sistemlə) bağlanıb. Bu hesabatı production-da pik saatlardan kənarda **sahib və ya ops**
işə salır, mən salmıram. Nəticə tezliyi və hansı şirkətlərə, növbələrə aid olduğunu göstərəcək.

## 4. Variantlar

| Variant | Qərar | Səbəb |
|---|---|---|
| A. Skanı rədd etmək (409) | **Rədd** | Real sorğu itir. Telefon onu ya atır, ya da dayanmadan təkrar göndərir. «Girişi heç nə bloklamır» qaydasına ziddir |
| B. Növbənin plan üzrə bitmə vaxtında bağlamaq | **Rədd** | Heç kimin skan etmədiyi vaxtı uydurur. Toplu bağlama elastik qrafikdə eyni səbəbdən 23:59 uydurmur |
| C. Real vaxtla bağlamaq, ödənişi 28 saatla kəsmək | Zəif | Qeyd düz qalır, amma hər hesabat, tabel və əmək haqqı yolu kəsimə əməl etməlidir. Oxuyan yer çoxdur, uyğunsuzluq riski böyükdür |
| D. Skanı bugünkü **giriş** saymaq, dünənki qeydi açıq saxlamaq | Yalnız səhər növbəsi olan gündə | Gecə işçisi üçün təhlükəlidir. Səhər 07:00 çıxışı «giriş» olur və axşam gəlişi onu bağlayır (07:00 → 20:00 ödənir), ya da [ayrıca tapıntıdakı](dat-001-skan-qeydi-silir.md) qayda onu silir. Xəta zəncirvari yayılır |
| **E. «Qeydə al, qərarı insana ver»** | **Tövsiyə** | Aşağıda |

## 5. Tövsiyə olunan dizayn (E + D-nin təhlükəsiz hissəsi)

Skan qeydi bağlayanda müddət `MaxSpanHours`-dan (28 saat) uzun olacaqsa:

1. **Köhnə qeyd bağlanmır.** Açıq qalır və «Çıxışı unudulan günlər» ekranına (`/admin/open-records`) düşür. Bu gün çıxışı unudulmuş hər gün
   kimi, düzələnə qədər 0 saat sayılır. Səhv 30 saat ödənmir, real vaxt da itmir.
2. **Skan tam saxlanır.** Onun vaxtı və id-si köhnə qeydə «skanla təklif olunan çıxış» kimi yazılır, məsələn yeni
   nullable sütunlar `ProposedCheckOutAtUtc` və `ProposedCheckOutScanId`. Yaxud bu yazılış
   [ayrıca tapıntı](dat-001-skan-qeydi-silir.md) ilə **ortaq** yoxlama cədvəlinə gedir (tövsiyə budur: hər iki hal üçün
   bir növbə). Audit sətrinə qeydin id-si, tarixi, giriş, skan vaxtı və alınacaq müddət yazılır (`SelfCorrection.Times`).
   `ProcessedScans` 31 gündən sonra silinir, ona görə yalnız ona güvənmək olmaz. Skanın selfisi də saxlanır.
3. **Bu gün səhər növbəsi varsa** (`shift.IsWorkingDay(today)` və başlama 12:00-dan əvvəl), skan bugünkü **giriş**
   kimi qeydə alınır. Bu, `NightScanRules.MayBeArrivalForLastNightsShift`-in qeyri-müəyyənlik qaydası ilə eynidir:
   «bu gün səhər növbəsi varsa, hər səhər skanı bugünkündür». Bununla real gəliş heç vaxt itmir. Dünənki qeyd 1-ci
   bənddəki kimi açıq qalır və təklif olunan çıxışı olmur.
4. **Bu gün səhər növbəsi yoxdursa** (gecə işçisi), heç bir qeyd açılmır və bağlanmır. Yalnız 2-ci bənd icra olunur.
   Növbəti axşam gəlişi adi qaydalarla bugünkü gecəni açır, ertəsi səhər də onu adi qaydada bağlayır. Xəta
   zəncirvari yayılmır.
5. **Telefona uğur cavabı** (200) gedir, ayrıca hərəkət adı ilə, məsələn `action = "CheckOutDeferred"`.
   - Bu ad 16 simvoldur və `ProcessedScans.RecordedAction`-a (`HasMaxLength(16)`) sığır.
   - Mətn Azərbaycan dilindədir, məsələn: «Skanınız qeydə alındı. Dünənki girişiniz (02:30) çox uzun açıq qalıb —
     rəhbəriniz vaxtı təsdiqləyəcək».
   - Telefon onu təkrar göndərmir və atmır. Təkrar gələn skana ledger eyni cavabı verir.
6. **Admin qərar verir.** Ekran girişi, təklif olunan çıxışı və müddəti göstərir. Admin real çıxışı yazır və ya günü
   iki yerə bölür: dünəni real çıxışla bağlayır, bu günü «Yarat» ilə yazır. Bütün bunları DAT-001 qoruyucusu yoxlayır.
   Təklif olunan vaxt 28 saatı keçdiyi üçün olduğu kimi tətbiq edilə bilməz.

Bu dizayn sistemin artıq bildiyi iki davranışın skan tərəfinə gətirilməsidir: elastik qrafikin uzun sessiyanı açıq
saxlaması və DAT-001-in sahə çıxışında 28 saatdan uzun günü açıq saxlaması.

## 6. Tətbiq addımları (təsdiq ediləndən sonra)

1. **Miqrasiya:** yalnız əlavə, nullable sütunlar və ya yeni yoxlama cədvəli. Miqrasiya açılışda özü tətbiq olunur,
   ona görə yayım pik saatlardan kənarda olmalıdır.
2. **Server — bir nöqtədə:** `CheckOutAsync`. Gecə qolu və gündüz yolu oradan keçir. Elastik yol 28 saata çatmır:
   əvvəlki gündən sessiyanı 16 saata qədər bağlayır, həmin günün sessiyası isə 24 saatdan qısadır. Hədd `ManualTimeRules.MaxSpan`, yəni eyni sabitdir.
3. **Ledger və idempotentlik:** `ProcessedScans.RecordedAction = "CheckOutDeferred"`. Oflayn təkrar eyni cavabı alır.
4. **Frontend əvvəl çıxmalıdır.** Bu gün canlı skan ekranı (`ScanPage.tsx`) yalnız `CheckIn`, `CheckOut` və
   `AlreadyRecorded` cavablarını tanıyır. Naməlum 200 cavabı xəta kartına düşür. Oflayn növbə (`offlineSync.ts`) isə
   onu «Göndərildi» kimi qəbul edir. Ona görə:
   - əvvəl yeni cavabı başa düşən tətbiq versiyası yayılmalıdır;
   - server açarı yalnız telefonlar yeniləndikdən sonra açılmalıdır.
5. **Admin ekranı:** «Çıxışı unudulan günlər» ekranında (`/admin/open-records`) «skanla təklif olunan çıxış» sütunu və bölmə əməliyyatı. Hər ikisi mövcud
   redaktə və «Yarat» yolları ilə işləyir, yəni DAT-001 qoruyucusu altında.
6. **Funksiya açarı:** məsələn `Attendance__DeferLongScanCheckOut`, default söndürülmüş. Compose faylının
   `environment:` blokunda da adlandırılmalıdır, çünki `.env`-dəki dəyər tək başına heç yerə çatmır (CLAUDE.md).
7. **Testlər:**
   - qayda üçün unit testləri;
   - real Scan endpoint-i ilə testlər:
     - gecə qolu 30 saat → saxlanır, bağlanmır;
     - 12 saatlıq gecə → adi bağlanır;
     - 24 saatlıq növbə + təhvil (≤ 28 saat) → adi bağlanır;
     - bu gün səhər növbəsi var → bugünkü giriş açılır;
     - oflayn təkrar → eyni cavab;
   - real PostgreSQL testləri: ledger, tranzaksiya, şəxs kilidi;
   - frontend vitest: yeni kart və oflayn tarixçədə mətn;
   - staging-də e2e.
8. **Yayım:**
   1. staging (test.qrlog.az), açar açıq, bir müddət müşahidə;
   2. production-da açar sönülü deploy, 07:30–09:30 və 17:00–19:00 aralığından kənarda;
   3. telefonlar yeniləndikdən sonra açar açılır.

## 7. Risklər

- **Siyasətə görə 28 saatdan uzun gerçək növbə:** belə növbəyə icazə verilmir. Saxlanır və admin həll edir.
- **Açıq qalan gün:** admin həll edənə qədər 0 saat sayılır. Bu, bu gün unudulmuş çıxışla eynidir. Adminlərə bu
  barədə əvvəlcədən deyilməlidir.
- **Köhnə tətbiq versiyaları:** yeni cavabı xəta kimi göstərə bilər. Ona görə 6.4-cü addımdakı ardıcıllıq
  qorunmalıdır.
- **Ayrıca tapıntı ilə qarşılıqlı təsir:** hər ikisi eyni yoxlama növbəsindən istifadə etsə, admin üçün bir ekran
  olur. Ayrı-ayrılıqda tətbiq olunsalar da toqquşmurlar: 3-cü bənd yalnız səhər növbəsi olan günə toxunur, tapıntının
  qaydası isə yalnız 12:00-dan gec başlayan növbəyə.

## 8. Ardıcıllıq

Bu iş açıq PR-lar birləşəndən sonra başlamalıdır:

- #93 (SEC-003, oflayn skan vaxtları) eyni skan axınına və oflayn qaydalara toxunur;
- #96 (bu PR) əl ilə yazmanın hədlərini və şəxs kilidini gətirir, plan onlara söykənir.

Kod dəyişikliyinə sahibin təsdiqi ilə başlanır.
