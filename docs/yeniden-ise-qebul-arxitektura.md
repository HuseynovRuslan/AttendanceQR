# Yenidən işə qəbul — gələcək arxitektura təklifi

*08.12.2026 · PR #95-in davamı (DAT-003, ikinci baxış, bənd 7) · **yalnız təklif, kod yazılmayıb***

## 1. Bu gün necədir

Bir `Employee` sətri bir insandır və bir əmək müddəti daşıyır: `HireDate` və `TerminationDate` (DAT-003 ilə
gəldi). Hesabın vəziyyəti (`IsActive`, `ActivatedAtUtc`) əmək müddətindən ayrıdır, avtomatik eyniləşdirilmir:
hesabı deaktiv etmək işdən çıxmaq deyil (sahibin qərarı, birinci mərhələ).

İşçi martda çıxıb, sentyabrda qayıdırsa, bu gün iki pis yol var:

| Yol | Nə olur |
|---|---|
| Eyni kartda tarixləri dəyişmək (`HireDate` = sentyabr, `TerminationDate` = boş) | Yanvar–mart ayları «işə qəbuldan əvvəl» olur. O ayların maaşı yenidən açılanda **sıfır** göstərir (`WorkedOutsideEmployment`). Martdakı çıxış tarixi itir, yalnız audit-də qalır |
| Yeni kart yaratmaq | Telefon nömrəsi, cihaz bağlaması, üz şəkli, PIN və tarixçə iki karta bölünür. Unikal telefon məhdudiyyəti mane ola bilər. Hesabatlarda eyni adam iki dəfə görünür |

Bundan başqa:

- Tabel yalnız **aktiv** işçiləri göstərir.
- Fasilə dövrü üçün gün qeydi yoxdur. Gecə işi yalnız aktiv işçilər üçün yazır.
- Yenidən aktivləşdirilən işçinin fasilə günləri tabeldə «Q» görünür (`docs/maas-tabel-uygunsuzlugu.md`, hal A və E).

## 2. Təklif: əmək müddətləri ayrıca cədvəldə

```
EmploymentPeriod
  Id, TenantId, EmployeeId
  StartDate        (məcburi — işə qəbul əmrindəki tarix; heç vaxt təxmin edilmir)
  EndDate          (boş = davam edir; son iş günü)
  StartOrderNo     (işə qəbul əmrinin nömrəsi, istəyə bağlı)
  EndReason        (öz arzusu / müqavilənin bitməsi / xitam / köçürmə / digər — siyahı mühasiblə təsdiqlənir)
  EndOrderNo
  CreatedByEmployeeId, CreatedAtUtc
```

- **Kəsişmə qadağandır.** PostgreSQL-də exclusion constraint:
  `EXCLUDE USING gist (EmployeeId WITH =, daterange(StartDate, EndDate, '[]') WITH &&)`.
  Bundan başqa API səviyyəsində yoxlama və aydın xəta (`PeriodsOverlap`) olur.
- **Eyni insan, eyni kart.** PIN, cihaz, üz qeydiyyatı, davamiyyət tarixçəsi və audit bir yerdə qalır.
- **Tarixçə audit-də.** Hər yaratma, dəyişmə və silmə köhnə və yeni dəyər, səbəb və icraçı ilə yazılır. Bu PR-ın
  `EmploymentDatesAudit` nümunəsi ilə yeni hadisə yaranır. Nömrəsi ən böyük mövcud nömrədən sonrakıdır:
  inteqrasiyadan sonra 46 `OfflineScanSuspicious`, 47 `ReferencePhotoReset`, 48 `EmploymentDatesChanged`-dir,
  opt-in modulları 49–53-ü, Faza 0-ın iki hadisəsi 54 və 55-i tutur (11.12-dəki birləşmə), yenisi 56 olur
  (`AuditEventTypeNumbersTests` bunu yoxlayır).
- `Employee.HireDate` / `TerminationDate` keçid dövründə **hesablanan** dəyərə çevrilir: cari, yoxdursa sonuncu
  müddətin tarixləri. Mövcud `PUT …/employment-dates` endpoint-i cari müddəti redaktə edən adapter olur. Beləliklə
  bütün `updateEmployee(` çağırışlarına toxunmaq lazım gəlmir (CLAUDE.md: `EmployeeUpdateRequest` boş sahəni
  silir).

### Miqrasiya

- `HireDate` yazılmış hər işçi üçün bir müddət yaranır: `HireDate` → `TerminationDate`.
- `HireDate` boş olan işçi üçün **heç bir müddət yaradılmır**. «Əmək müddəti məlum deyil» xəbərdarlığı qalır.
  Tarix qeydiyyat, aktivləşdirmə və ya ilk skan tarixindən **götürülmür**.

## 3. Hesablamalar necə dəyişir

| Yer | İndi | Sonra |
|---|---|---|
| `PayrollCalendar.Build` | `hireDate`, `terminationDate` | `Func<DateOnly, bool> employedOn` — hər hansı müddət günü əhatə edirmi. Qalan məntiq dəyişmir |
| Maaş qeydləri | `Prorated`, `NoHireDate`, `EmploymentUnknown` | + dövr daxilində fasilə: «İşdə deyildi: dd.MM — dd.MM» |
| Tabel siyahısı | Aktiv üzvlər | Ayla kəsişən müddəti olan işçilər, deaktiv də olsa. Müddətdən kənar günlər «–» yazılır. Fasilə günlərindəki «Q» yox olur (hal A, E, F) |
| Gecə işi | Aktiv və aktivləşdirilmiş | Dəyişmir. Hesab aktivliyi davamiyyətin texniki şərtidir |
| `IsStillOnboarding` | İlk davamiyyət — bütün tarixçə üzrə | Yenidən qəbulda yeni müddətin başlanğıcından güzəşt hesablanır. Telefon yenidən quraşdırılır, köhnə ilk skan yeni müddətin günlərini «qayıb» etməməlidir |
| Bağlanmış aylar | — | Köhnə müddətin bağlanmış ayları dəyişmir (`maas-tarixce-ve-ay-baglama-plani.md`). Yeni müddət əlavə etmək keçmiş aya toxunmur. Kəsişmə qadağası bunu təmin edir |

## 4. İstifadəçi axını

1. **İşdən çıxma** — profildə «Əmək müddətini bitir»: son iş günü, səbəb və əmr nömrəsi. Ardınca ayrıca sual:
   «Hesabı da deaktiv edək?». Bu ayrıca, açıq addımdır, avtomatik deyil.
2. **Yenidən işə qəbul** — deaktiv işçinin profilində «Yenidən işə qəbul»: başlanğıc tarixi (məcburi), əmr
   nömrəsi, səbəb, istəyə bağlı yeni maaş (A3, `SalaryRevision`). Ardınca «Hesabı aktivləşdir». Telefon və PIN
   axını bu gün olduğu kimi qalır.
3. **Profil** — «Əmək müddətləri» siyahısı: hər müddət, onun səbəbləri və dəyişiklik tarixçəsi. İndiki «Əmək
   müddəti» kartı bunun ilk sətridir.

## 5. Sahibin və mühasibin qərarı tələb olunanlar

1. İşdən çıxma səbəblərinin siyahısı və əmr nömrəsinin məcburi olub-olmaması.
2. Yenidən qəbulda məzuniyyət hüququ və iş stajı. Əmək qanunvericiliyi ilə bağlıdır, hüquqşünasla təsdiqlənməlidir.
   Bu sistem indi məzuniyyət balansı hesablamır.
3. Ay ərzində çıxıb həmin ay qayıdan işçi — iki müddət bir ayda. Hesablama texniki olaraq hazırdır: norma ayın
   özünündür, ödənilən günlər müddətlərin cəmidir. Bunun mühasibat qaydası ilə uyğunluğu təsdiqlənməlidir.
4. Maaş dəyişikliyi yenidən qəbul zamanı — `SalaryRevision` (qərar siyahısı, Q-13).

## 6. Mərhələlər

| Faza | Məzmun |
|---|---|
| 1 | `EmploymentPeriod` cədvəli, miqrasiya (yalnız yazılmış tarixlər), exclusion constraint, audit, `employedOn` ilə `PayrollCalendar` |
| 2 | Profil: müddətlər siyahısı, «Əmək müddətini bitir», «Yenidən işə qəbul» |
| 3 | Tabel siyahısı müddətlərə görə; müddətdən kənar «–»; yenidən qəbulda onboarding güzəşti |
| 4 | Köhnə `HireDate` / `TerminationDate` sütunlarının ləğvi — bütün oxuyanlar keçdikdən sonra |

**Testlər:**

- mart–sentyabr fasiləsi ödənilmir və tutulmur;
- yanvar–mart ayının maaşı yeni müddət əlavə ediləndən sonra dəyişmir;
- kəsişən müddət rədd edilir;
- tarixi olmayan işçi üçün müddət yaradılmır;
- tabeldə fasilə günləri «–» yazılır, «Q» yazılmır;
- ay ərzində iki müddət olduqda iş günləri toplanır.
