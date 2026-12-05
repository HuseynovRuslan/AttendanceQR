# `main`-in qorunması, GitHub API limiti və production təsdiqi

Faza 1.1, 05.12.2026. Sahib və gələcək tərtibatçılar üçün.

## 1. Niyə

- **API limiti.** Deploy skripti CI-ın nəticəsini GitHub API-dən tokensiz soruşurdu. Tokensiz limit IP ünvanı üçün saatda **60 sorğudur** və bu kompüterdən gedən bütün tokensiz sorğular onu paylaşır. 04.12-də limit iki dəfə bitdi və deploy 8 dəqiqə gözlədi.
- **Qiymətləndirmədən əvvəl merge.** PR #89 müstəqil qiymətləndirmədən əvvəl `main`-ə merge olundu: heç bir qayda buna mane olmurdu. Deploy helper `main`-in ucunu yaydığı üçün `main`-ə düşən hər şey növbəti deploy-un içinə düşür.

## 2. GitHub API üçün yalnız oxuyan token (bu kompüterdə)

1. GitHub → **Settings → Developer settings → Personal access tokens → Fine-grained tokens → Generate new token**.
   - **Repository access:** *Only select repositories* → `AttendanceQR`.
   - **Permissions:** Repository permissions:
     - *Actions*: **Read-only**;
     - *Checks*: **Read-only** (siyahıda varsa);
     - *Commit statuses*: **Read-only**.
     *Metadata: Read-only* özü əlavə olunur. **Başqa heç nə seçməyin.**
   - **Expiration:** 90 gün. 80-ci günə xatırlatma qoyun.
2. Tokeni PowerShell-də saxlayın. Çata və ya fayla yazmayın, yalnız gizli sahəyə daxil edin:
   ```powershell
   powershell -ExecutionPolicy Bypass -File ops\owner-pc\Save-GitHubReadToken.ps1
   ```
   - Skript əvvəlcə tokeni yoxlayır. Sonra onu **Windows DPAPI** ilə şifrələyib `%USERPROFILE%\.qrlog\github-ro.token` faylına yazır. Faylı yalnız bu Windows istifadəçisi, yalnız bu kompüterdə aça bilər.
   - Token yazma icazəlidirsə, skript xəbərdarlıq edir.
3. Deploy-dan əvvəl CI yoxlaması:
   ```powershell
   powershell -ExecutionPolicy Bypass -File ops\owner-pc\Wait-CiGreen.ps1 -Sha <40 simvollu commit>
   ```
   - Hamısı yaşıldırsa, `0` qaytarır.
   - Token varsa, limit saatda **5 000** olur.
   - Dəyişməmiş cavab (`If-None-Match`/304) limitdən sayılmır.
   - Limit bitəndə skript GitHub-ın bildirdiyi bərpa vaxtını gözləyir, uğursuz olmur.

**Edilməyəcəklər:**
- Git Credential Manager-dəki tokeni bu iş üçün götürmək (o, repo-ya yazma tokenidir);
- tokeni repo-ya, `.env`-ə, log-a və ya çata qoymaq.

## 3. `main` üçün qayda (ruleset)

Fayl: `docs/github/main-ruleset.json`. GitHub → repo → **Settings → Rules → Rulesets → New ruleset → Import a ruleset** → bu faylı seçin → **Create**.

Qaydanın etdikləri:

| Qayda | Nəticə |
|---|---|
| `pull_request` | `main`-ə birbaşa push olmaz, yalnız PR ilə |
| `required_approving_review_count: 1` | PR-ı **müəllifdən başqa** biri təsdiqləməlidir; sonuncu push-dan sonra yenidən; bütün şərhlər həll olunmalıdır |
| `required_status_checks` (3 CI işi, `strict`) | Backend, Frontend və Release scripts yaşıl olmadan, və PR `main`-in son vəziyyəti ilə yoxlanmadan merge olmaz. `integration_id: 15368` — nəticə yalnız **GitHub Actions**-dan qəbul olunur: başqa token və ya tətbiq eyni adla «yaşıl» status yaza bilməz |
| `non_fast_forward`, `deletion` | `main`-ə force-push etmək və onu silmək olmaz |
| `bypass_actors: []` | **Heç kim, admin də, bu qaydalardan yan keçə bilməz** |

⚠ **Tək sahib problemi.** `required_approving_review_count: 1` olduqda PR-ı müəllif özü təsdiqləyə bilmir. Repo-da yazma hüququ olan ikinci bir GitHub hesabı lazımdır, məsələn, komandadan bir tərtibatçı və ya ayrıca «reviewer» hesabı. Belə hesab yoxdursa, iki yol var:
- `docs/github/main-ruleset-solo.json` faylını import edin: o, eyni qaydadır, yalnız insan təsdiqi `0`-dır. PR, yaşıl CI, force-push və silmə qadağası, `bypass_actors: []` yenə məcburidir;
- ya da ikinci hesabı repo-ya **Write** hüququ ilə əlavə edin və əsas faylı import edin.

İkisini birlikdə import etməyin: iki ruleset birləşir və ən sərt olanı işləyir.

## 4. Production deploy-un ayrıca təsdiqi

Bu gün deploy üç ayrı mexanizmdən keçir. Hamısı mövcuddur, bu fazada dəyişdirilmədi:

1. **Serverdəki helper** (`/usr/local/sbin/qrlog-prod-release`):
   - yalnız `main`-in ucunu yayır;
   - 07:00–09:30 və 16:30–19:00 arası işləmir;
   - yalnız əlavə xarakterli miqrasiyaları qəbul edir;
   - əvvəlcə ehtiyat nüsxə alır;
   - `/health` uğursuz olsa, özü geri qayıdır.
2. **Sahibin açıq təsdiqi:** `2-deploy.ps1 deploy`-da `DEPLOY` sözünü sahib özü yazır. Claude üçün isə bir konkret buraxılışa aid açıq «deploy et» cümləsi lazımdır.
3. **GitHub Actions yolu** (`production-deploy.yml`, yalnız `workflow_dispatch`): `environment: production` ilə qorunur. GitHub → **Settings → Environments → production → Required reviewers**-də sahibin özü göstərilməlidir. Bunu bir dəfə yoxlayın.

Ruleset (3-cü bölmə) bunların qarşısında dördüncü qatdır: `main`-ə düşən kod yoxlanmış və yaşıldır, ona görə helper-in yaydığı ucda yoxlanmamış kod olmur.
