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
| Q-6 | **Yuvarlaqlaşdırma** | Hər məbləğ «maaş × gün ÷ norma» düsturu ilə, ayın 1-dən yığılan saya görə **bir dəfə** qəpiyə yuvarlaqlaşdırılır (yarım yuxarı). Ayın hissələri ayın özünə bərabər toplanır. Gündəlik məbləğ yalnız məlumat üçündür *(2-ci mərhələ)* | Mühasibin standart qaydası başqadırsa (məs. «gündəlik × gün») bildirsin. O halda 1–2 qəpik fərq olur | Təsdiq |
| Q-7 | **Tutulmanın həddi** | Ayın tutulması ayın hesablananını keçmir. Mənfi maaş və növbəti aya borc yoxdur, hər ay ayrıca *(1-ci mərhələ, baxışdan sonra)* | (a) indiki; (b) fərqi borc kimi növbəti aya keçirmək | (a). (b) ayrıca uçot tələb edir |
| Q-8 | **Gün qeydi olmayan iş günü** | Ödənilir, tutulmur, sətirdə `MissingDayRows` + say. Tabel həmin günü «Q» yazır *(əvvəldən ödənilirdi; qeyd 2-ci mərhələdə əlavə olundu)* | Bax `docs/maas-tabel-uygunsuzlugu.md`, bölmə 5 | Ödəmək, mənbəni düzəltmək. Tutmaq tövsiyə edilmir |
| Q-16 | **Ödənişsiz məzuniyyətə düşən istirahət və bayram** | Tutulmur — yalnız iş günləri *(1-ci mərhələ, DAT-002)* | — | Təsdiq |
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
| Q-11 | **Proqnozun fərziyyəsi** | Qalan iş günlərinin hamısı ödənilir, qeydə alınmış ödənişsiz məzuniyyət çıxılır. Gələcək qayıb, xəstəlik və qrafik dəyişikliyi nəzərə alınmır. Proqnoz faktiki məbləğə qarışmır, ayrıca bölmədə və ayrıca Excel vərəqində göstərilir *(2-ci mərhələ)* | — | Təsdiq |
| Q-12 | **Ay ortasında filialı dəyişən işçi + filial süzgəci** | Hər filialın maaşı bu işçinin tam ayını ödəyir, çünki qeydsiz günlər ödənilir. «Hamısı» süzgəci düzgündür *(əvvəldən; indi `MissingDayRows` ilə görünür)* | (a) maaşı yalnız «Hamısı» ilə hesablamaq (proses qaydası); (b) filial süzgəcində yalnız o filialın günlərini ödəmək | (a) dərhal, (b) ayrıca tapşırıq kimi |
| Q-13 | **Ay ortasında maaş dəyişikliyi** | Maaşın tarixçəsi yoxdur. Hesabat **bu günkü** maaşı bütün dövrə, keçmiş aylara da tətbiq edir. Maaş dəyişikliyi audit-ə yazılmır *(əvvəldən)* | (a) günlərə mütənasib — köhnə maaş dəyişikliyə qədər, yeni maaş sonra; (b) ayın 1-dəki maaş; (c) ayın sonundakı maaş | (a). Texniki plan: `maas-tarixce-ve-ay-baglama-plani.md`, A3 |
| Q-14 | **Ayın bağlanması** | Bağlama yoxdur: keçmiş ay hər açılışda yenidən hesablanır | Bax `maas-tarixce-ve-ay-baglama-plani.md`, bölmə 5 | Faza 1 |
| Q-15 | **Ödənişli məzuniyyət, icazə, ezamiyyət** | Adi iş günü kimi maaşla ödənilir *(əvvəldən)*. Məzuniyyət haqqının qanunvericilikdəki hesablanma qaydası (orta əməkhaqqı) sistemdə modelləşdirilməyib | (a) indiki, fərqi mühasib düzəldir; (b) modelləşdirmək | Mühasib və hüquqşünas təsdiqləsin |

## E. Qərar verildikdən sonra

Hər qərar ayrıca PR olur, testi ilə birlikdə. Testlərdəki gözlənilən rəqəmlər qərarın özünü sənədləşdirir.
Bağlanmış ay (Q-14) gəlməzdən əvvəl qayda dəyişəndə keçmiş ayların rəqəmləri də dəyişir. Ona görə qayda
dəyişiklikləri ayın əvvəlinə planlaşdırılmalı və mühasibə əvvəlcədən xəbər verilməlidir.
