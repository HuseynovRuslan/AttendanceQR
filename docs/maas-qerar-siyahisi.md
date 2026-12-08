# Maaş hesablaması — sahibin və mühasibin qərar siyahısı

*08.12.2026 · PR #95 (`fix/payroll-calculation`) · sahibin ikinci baxışı, bənd 8 və 9*

Bu siyahı hüquqi və ya mühasibat təsdiqi tələb edən maaş qaydalarını bir yerə toplayır. **Bu PR onların heç birini
öz başına dəyişmir.** Hər sətirdə sistemin bu günkü davranışı və onun haradan gəldiyi göstərilir:

- **əvvəldən** — PR #95-dən əvvəl də belə idi;
- **1-ci mərhələ** — DAT-002 / DAT-003 düzəlişi, sahib qəbul edib;
- **2-ci mərhələ** — sahibin ikinci baxışında istənilən dəyişiklik.

«Tövsiyə» sütunu texniki rəydir, qərar deyil. Hüquqi məsələlərdə (Əmək Məcəlləsi, DSMF, vergi) son söz
hüquqşünasın və mühasibindir.

## A. Sahibin xüsusi soruşduğu üç məsələ

### Q-1. İş günü olmayan gündə «Qayıb»

- **İndi (əvvəldən):** əmək müddəti daxilində hər «Qayıb» tutulur, şənbə, bazar və ya bayram olsa belə. Gündəlik
  məbləğ həmin ayın normasına görədir. Ayın tutulması ayın hesablananını keçmir. Sətirdə `AbsentOnNonWorkingDay`
  qeydi var: «Qrafikə görə iş günü olmayan gündə «Qayıb» var — çıxılıb, yoxlayın».
- **Necə yaranır:** istirahət günündə «Qayıb yaz» basılıb, ya da gün yazılandan sonra qrafik dəyişib və gün indi
  istirahət sayılır.
- **Seçimlər:**
  - (a) indiki kimi tutmaq;
  - (b) heç vaxt tutmamaq — iş günü olmayan gündə işə gəlməmək mümkün deyil;
  - (c) yalnız həmin gün üçün plan sətri (`ShiftOverride`, növbə və ya əvəzləmə) varsa tutmaq — o gün işə çağırılıb.
- **(a)-nın yan təsiri (müstəqil yoxlama, 08.12.2026):** belə gün olan ayın cəmi dövrün necə bölünməsindən asılı
  olur. 660 ₼, 1–4 dekabr qayıb, şənbə 5 dekabrda da «Qayıb»: 1–31 dekabr hesabatı 510 ₼ ödəyir, 1–5 və 6–31
  hesabatları isə birlikdə 540 ₼ (0 + 540). Səbəb: ayın hissəsində tutulma həmin hissənin hesablananını keçmir,
  şənbə isə hesablanana düşmür. (b) və (c) bu fərqi aradan qaldırır.
- **Tövsiyə:** (c), yoxsa (b). Normada olmayan günü tutmaq «ödənilməyən günü tutmaq» deməkdir. Seçim isə
  sahibindir.

### Q-2. İş günü norması olmayan ay

- **İndi (1-ci mərhələ, müvəqqəti):** işçinin qrafikinə görə ayda heç bir iş günü yoxdursa, norma təqvim günləri
  ilə götürülür (28–31). Sətirdə `CalendarNorm` qeydi var. Məsələn: elastik növbə və heç bir gün seçilməyib, ya da
  bütün ay bayramdır. Əvvəlki kod belə ayda bütün maaşı ödəyirdi və heç nə tutmurdu, ayın 30-da işə qəbul olunana
  da.
- **Seçimlər:**
  - (a) təqvim günləri (indiki);
  - (b) filialın standart iş həftəsi;
  - (c) belə ay maaş hesablamasından əvvəl **xəta** sayılır: qrafik düzəldilməlidir, sətir hesablanmır;
  - (d) o ay üçün nə ödəmək, nə tutmaq.
- **Tövsiyə:** (c), (a) isə ehtiyat variantı kimi qeydlə qalsın. Normasız ay qrafik xətasıdır, maaş qaydası
  deyil.

### Q-3. Xəstəlik vərəqəsi

- **İndi (əvvəldən):** xəstəlik günləri (`LeaveType.Sick`) adi iş günü kimi **tam ödənilir**: norma günüdür, tutulmur.
  Sistem müavinəti hesablamır. İşəgötürənin və DSMF-nin payını, stajdan asılı faizi və orta əməkhaqqını
  modelləşdirmir. Excel-də «Xəstəlik» sütunu günləri ayrıca göstərir.
- **Seçimlər:**
  - (a) indiki kimi — sistem tam ödəyir, mühasib müavinəti kənarda hesablayıb düzəldir;
  - (b) xəstəlik günləri bu cədvəldə ödənilmir (ödənişsiz kimi tutulur), müavinəti mühasib ayrıca hesablayır;
  - (c) müavinəti modelləşdirmək — staja görə faiz, işəgötürən və fond günləri, orta əməkhaqqı. Hüquqi təsdiqlə
    ayrıca layihədir.
- **Tövsiyə:** qərar verilənə qədər (a), Excel-də isə «xəstəlik müavinəti bu cədvəldə hesablanmayıb» qeydi.
  (b) və (c) yalnız hüquqşünas və mühasib təsdiqi ilə.

## B. Normanın və günlərin qaydaları

| # | Mövzu | İndi | Seçimlər | Tövsiyə |
|---|---|---|---|---|
| Q-4 | **Normanın mənbəyi** | İşçinin öz qrafikinə görə ayın iş günləri (növbə, rotasiya, plan), şirkət və filial bayramları çıxılır *(1-ci mərhələ)*. Dekabr 2026-da altı günlük növbədə norma 26, beş günlükdə 22 olur | (a) öz qrafiki; (b) dövlətin rəsmi iş vaxtı balansı — bütün işçilərə eyni norma; (c) müqavilədəki həftəlik saat | Mühasib təsdiqləsin. (a) ilə (b) arasında fərq altı günlük işçilərin gündəlik dərəcəsini dəyişir |
| Q-5 | **Verilmiş «İstirahət»** | Normadan çıxır: ayın norması kiçilir, gündəlik dərəcə artır. Tam ay yenə tam maaşdır *(1-ci mərhələ)* | (a) indiki; (b) ödənilən norma günü kimi saymaq (məzuniyyət kimi) | (b) daha neytraldır: istirahət verilməsi başqa günün qiymətini dəyişməz. Qərar sahibindir |
| Q-6 | **Yuvarlaqlaşdırma** | Hər məbləğ «maaş × gün ÷ norma» düsturu ilə, ayın 1-dən yığılan saya görə **bir dəfə** qəpiyə yuvarlaqlaşdırılır (yarım yuxarı). Tam işlənmiş ay maaşın özüdür, tam qayıb ay maaşı tam tutur, ayın əvvəlindən istənilən günə qədər olan hesablama ayın hesablamasının davamıdır. Ay hissələrlə (avans 1–15, qalıq 16–31) hesablananda **hesablanan** həmişə ayın özünə bərabər toplanır; **çıxılan və ödəniləcək** isə hissənin bütün iş günləri tutulanda 1 qəpik fərqlənə bilər (müstəqil yoxlama: tək bölgülərin 3,8 %-i). Misal: 645,15 ₼, 10 dekabrdan hər iş günü qayıb — ay 205,27, hissələr 205,28 + 0,00. Gündəlik məbləğ yalnız məlumat üçündür *(2-ci mərhələ)* | Bütün xüsusiyyətləri birdən saxlayan yuvarlaqlaşdırma yoxdur: (a) indiki — ay düsturla dəqiqdir, eyni gün sayı eyni məbləğdir, hissələr nadir hallarda 1 qəpik fərqlənir; (b) hər günün öz dəyəri — hissələr həmişə toplanır, amma eyni sayda qayıb iki işçidə 29,32 və 29,33 ola bilər; (c) ödəniləcək = maaş × ödənilən gün ÷ norma, çıxılan isə fərq kimi — ödəniləcək düsturla dəqiqdir, çıxılan isə «maaş × qayıb ÷ norma»dan 1 qəpik fərqlənə bilər. Mühasibin standart qaydası başqadırsa (məs. «gündəlik × gün»), bildirsin | (a) + proses qaydası: avans ayın hesabına ödənişdir, yekun ödəniş = tam ay hesabatı − avans. Mühasib təsdiqləsin |
| Q-7 | **Tutulmanın həddi** | Ayın tutulması ayın hesablananını keçmir. Mənfi maaş və növbəti aya borc yoxdur, hər ay ayrıca *(1-ci mərhələ, baxışdan sonra)*. Hədd istənilən dövrün hər ayına düşən **hissəyə** tətbiq olunur — tam ay hesabatında bu, ayın özüdür. Hissələrə bölünəndə nəticəsi Q-1 və Q-6-da | (a) indiki; (b) fərqi borc kimi növbəti aya keçirmək | (a). (b) ayrıca uçot tələb edir |
| Q-8 | **Gün qeydi olmayan iş günü** | Ödənilir, tutulmur, sətirdə `MissingDayRows` + say. Tabel həmin günü «Q» yazır *(əvvəldən ödənilirdi; qeyd 2-ci mərhələdə əlavə olundu)* | Bax `docs/maas-tabel-uygunsuzlugu.md`, bölmə 5 | Ödəmək, mənbəni düzəltmək. Tutmaq tövsiyə edilmir |
| Q-16 | **Ödənişsiz məzuniyyətə düşən istirahət və bayram** | Tutulmur — yalnız iş günləri *(1-ci mərhələ, DAT-002)* | — | Təsdiq |
| Q-19 | **Qeydə alınmış ödənişsiz məzuniyyət, gün qeydi yoxdur** | Ödənilir, tutulmur: pul gün qeydlərindən oxunur. Belə günlər əsasən deaktiv hesabda olur — gecə işi deaktiv hesaba gün yazmır. Sətirdə `UnpaidLeaveWithoutDays` qeydi və günlərin sayı var *(əvvəldən; say 2-ci mərhələdə əlavə olundu)*. Müstəqil yoxlama: 660 ₼, 1–10 dekabr işləyib, 11–31 dekabr ödənişsiz məzuniyyət, hesab deaktiv — 660 ödənilir, 240 yox. 8 dekabrdakı proqnoz isə 240 göstərirdi: günlər keçəndən sonra məbləğ artır | (a) indiki — ödəmək, qeyd və say ilə; (b) məzuniyyət qeydindən tutmaq — qeyd adminin açıq əməlidir, təxmin deyil; tutulan günlər «Ödənişsiz (tutulan iş günü)» sütununa düşür | (b). Qərar verilənə qədər mühasib həmin günləri sətirdəki saya görə əl ilə tutsun |
| Q-17 | **Əlavə saat, tez çıxma, tez gəlmə** | Yalnız saat kimi göstərilir, pula çevrilmir *(əvvəldən)* | Əlavə saat ödənişi — Əmək Məcəlləsi ilə | Ayrıca layihə |

## C. Əmək müddəti

| # | Mövzu | İndi | Seçimlər | Tövsiyə |
|---|---|---|---|---|
| Q-9 | **Deaktiv hesab, işdən çıxma tarixi yoxdur** | Maaş dövrün sonuna qədər hesablanır (deaktiv etmək işdən çıxmaq deyil). Sətirdə `NoTerminationDate` var, Excel-in başında xəbərdarlıq var *(1-ci mərhələ)* | (a) indiki; (b) deaktiv edilmə gününə qədər ödəmək; (c) tarix yazılmayana qədər sətri hesablamamaq | (a) + xəbərdarlıq. (b) sahibin əvvəlki qərarına ziddir: deaktiv etmək kilid və ya səhv də ola bilər |
| Q-10 | **İşə qəbul tarixi yoxdur** | Dövrün əvvəlindən işləmiş sayılır. Sətirdə `EmploymentUnknown` və ya `NoHireDate`, Excel-in başında say, ekranda banner və profil kartında xəbərdarlıq var. **Tarix təxmin edilmir** *(2-ci mərhələ)* | (a) indiki; (b) tarix yazılmayana qədər sətri hesablamamaq | (a). Ay bağlanması gələndə (b) bağlama şərti ola bilər (Q-14) |
| Q-18 | **Əmək müddətindən kənar gün** | Kənarda qayıb tutulmur, kənarda iş ödənilmir. Hər ikisi qeyd olunur *(1-ci mərhələ)* | — | Təsdiq. Tarix, yoxsa davamiyyət səhvdir — bunu insan yoxlayır |

## D. Hesabat və dövr

| # | Mövzu | İndi | Seçimlər | Tövsiyə |
|---|---|---|---|---|
| Q-11 | **Proqnozun fərziyyəsi** | Qalan iş günlərinin hamısı ödənilir, qeydə alınmış ödənişsiz məzuniyyət çıxılır. Gələcək qayıb, xəstəlik və qrafik dəyişikliyi nəzərə alınmır. Proqnoz faktiki məbləğə qarışmır, ayrıca bölmədə və ayrıca Excel vərəqində göstərilir. Proqnoz məbləğləri **bütün dövr** üçündür (faktiki + qalan günlər) və «Proqnoz (bütün dövr)» adlanır. Yalnız dövrdə artıq gün qeydi olan işçilər daxildir: qalan günlərdə işə başlayacaq işçi proqnozda yoxdur; hələ başlamamış dövr üçün proqnoz göstərilmir, bunun səbəbi yazılır *(2-ci mərhələ)* | Proqnoza yeni işçiləri də daxil etmək — ayrıca tapşırıq | Təsdiq |
| Q-12 | **Ay ortasında filialı dəyişən işçi + filial süzgəci** | Hər filialın maaşı bu işçinin tam ayını ödəyir, çünki qeydsiz günlər ödənilir: 16 dekabrda keçən 660 ₼-lıq işçi iki filial hesabatında cəmi 1 320 ₼ alır (müstəqil yoxlama). Şirkət üzrə «Hamısı» düzgündür — 660. Menecerin «Hamısı»sı isə yalnız öz filiallarıdır və eyni riski daşıyır *(əvvəldən. İnteqrasiyada xəbərdarlıq gücləndirildi, pul dəyişmədi: server hər sətir üçün başqa filialda qeydi olan günləri sayır — `OtherBranchDays` qeydi və sayı; hesabat şirkətin hamısını əhatə etmirsə `PartialScope`. Maaş səhifəsi bunu istənilən əhatədə, menecerin «Hamısı»sında da göstərir və sətri nişanlayır; Excel-də 4-cü sətirdə qeyd, sətirdə ad və «Ödəniləcək» rənglənir. 08.12.2026, 2-ci tur: (a) sahibin göstərişi ilə qüvvədədir və hesabat bunu özü deyir — `FinalPayroll` yalnız şirkət səviyyəsində, filial seçilmədən açılan «Hamısı»da doğrudur: ekranda «Yekun maaş hesabatı», qalan hər görünüşdə «Filial üzrə baxış — yekun ödəniş deyil»; Excel başlığı və fayl adı da belədir (`_yekun` / `_filial-baxis-yekun-deyil`). Heç bir məbləğ dəyişmədi)* | (a) maaşı yalnız şirkət üzrə «Hamısı» ilə hesablamaq (proses qaydası); (b) filial süzgəcində norma gününü yalnız gün qeydi həmin filialda olan filial ödəsin (aid etmə); (c) günün filialını gün qeydinə bərkitmək — yenidən hesablama onu dəyişməsin | (a) qəbul edildi (08.12.2026) və hesabatda etiketlənir; (b) və (c) ayrıca tapşırıq kimi. Sahibə ayrıca təklif sənədi verilib (Q12_FILIAL_TEKLIF.md) |
| Q-13 | **Ay ortasında maaş dəyişikliyi** | Maaşın tarixçəsi yoxdur. Hesabat **bu günkü** maaşı bütün dövrə, keçmiş aylara da tətbiq edir. Maaş dəyişikliyi audit-ə yazılmır *(əvvəldən)* | (a) günlərə mütənasib — köhnə maaş dəyişikliyə qədər, yeni maaş sonra; (b) ayın 1-dəki maaş; (c) ayın sonundakı maaş | (a). Texniki plan: `maas-tarixce-ve-ay-baglama-plani.md`, A3 |
| Q-14 | **Ayın bağlanması** | Bağlama yoxdur: keçmiş ay hər açılışda yenidən hesablanır | Bax `maas-tarixce-ve-ay-baglama-plani.md`, bölmə 5 | Faza 1 |
| Q-15 | **Ödənişli məzuniyyət, icazə, ezamiyyət** | Adi iş günü kimi maaşla ödənilir *(əvvəldən)*. Məzuniyyət haqqının qanunvericilikdəki hesablanma qaydası (orta əməkhaqqı) sistemdə modelləşdirilməyib | (a) indiki, fərqi mühasib düzəldir; (b) modelləşdirmək | Mühasib və hüquqşünas təsdiqləsin |

## E. Qərar verildikdən sonra

Hər qərar ayrıca PR olur, testi ilə birlikdə. Testlərdəki gözlənilən rəqəmlər qərarın özünü sənədləşdirir.
Bağlanmış ay (Q-14) gəlməzdən əvvəl qayda dəyişəndə keçmiş ayların rəqəmləri də dəyişir. Ona görə qayda
dəyişiklikləri ayın əvvəlinə planlaşdırılmalı və mühasibə əvvəlcədən xəbər verilməlidir.
