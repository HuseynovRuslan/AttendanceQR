import { SubPageHeader } from '../components/SubPageHeader'
import { isIosApp } from '../lib/host'

/**
 * The in-app data notice — what this app takes off your phone, in the language of the person it is
 * about rather than of a lawyer.
 *
 * It is a SUMMARY and says so. The authoritative text is the published policy at qrlog.az/mexfilik/,
 * and this page links to it rather than restating it: the previous version of this file was written
 * independently and drifted into two claims the published policy contradicts — that check-in photos
 * "are deleted automatically" after a short time, and that only the company's management ever sees
 * them, which quietly omits that the photo is stored at Cloudflare R2 and compared at AWS. A second
 * privacy text is a second thing to keep true, and this one lost.
 *
 * So: everything here is either verifiable in this codebase or a link to the policy of record.
 */
export function PrivacyPage() {
  return (
    <div className="min-h-screen bg-slate-50">
      <SubPageHeader title="Məlumatlarınız" />
      <main className="mx-auto max-w-md space-y-4 p-4 pb-16">
        <Section title="Bu tətbiq nə üçündür">
          İşə gəldiyinizi qeyd etmək üçün. Bu qeyd əməkhaqqınızın hesablanmasının əsasıdır.
        </Section>

        <Section title="Nə toplanır">
          <List
            items={[
              ['📍 Yerləşdiyiniz yer', 'Yalnız skan etdiyiniz an — iş yerində olduğunuzu yoxlamaq üçün. Gün ərzində sizi izləmir, arxa fonda yer məlumatı yığmır. Yerin dəqiqliyi və (Android tətbiqində) saxta məkan proqramından gəlib-gəlmədiyi də qeyd olunur və rəhbərə göstərilir; skanı dayandırmır.'],
              ['📸 Giriş şəkli', 'Skan anında çəkilən şəkil — girişin sizin tərəfinizdən edildiyini təsdiqləmək üçün.'],
              // A company switches the exit check on for itself — said with "if", for everyone, as the visits are.
              ['📸 Çıxış şəkli', 'Yalnız şirkətiniz çıxışda üz yoxlamasından istifadə edirsə: çıxış skanı anında çəkilən şəkil. Çıxışı sizin etdiyinizi yoxlamaq üçün etalon şəklinizlə müqayisə olunur. Kamera açılmasa belə çıxışınız qeydə alınır — şəklin niyə olmadığı rəhbərə göstərilir.'],
              // A company switches visits on for itself, so the line says "if"; it is here for everyone because a
              // notice that changes with a company setting is one an employee cannot quote back.
              ['🧭 Ziyarət qeydləri', 'Yalnız şirkətiniz «Ziyarət qeydləri»ndən istifadə edirsə və yalnız «Ziyarəti qeyd et» düyməsini basdığınız an: yeriniz, onun dəqiqliyi və həmin an çəkilən şəkil. Şəkil ziyarəti sizin etdiyinizi yoxlamaq üçün etalon şəklinizlə müqayisə olunur. Saxta məkan proqramı aşkarlanarsa ziyarət qeyd olunmur. Ziyarətlər arasında yeriniz yığılmır.'],
              // Listed separately from the check-in photo on purpose: this one is OPTIONAL, chosen by
              // the employee, and compared to nothing. Saying so is the difference between a notice
              // that describes the app and one that merely mentions photographs.
              ['👤 Profil şəkli', 'Yalnız siz özünüz əlavə etsəniz — məcburi deyil. Heç nə ilə müqayisə olunmur, istənilən vaxt silə bilərsiniz.'],
              ['🕒 İş vaxtı', 'Giriş-çıxış saatları, davamiyyət, icazə və məzuniyyət qeydləri, tətbiqi son açma vaxtınız.'],
              ['💼 İş məlumatları', 'Ad, vəzifə, filial, telefon, əməkhaqqı.'],
              // The iPhone app has no browser: the id is one the app keeps on the phone itself.
              ['📱 Cihaz', `${isIosApp() ? 'Tətbiqin bu telefonda saxladığı identifikator' : 'Telefonunuzun brauzer identifikatoru'} — başqasının sizin yerinizə giriş etməsinin qarşısını almaq üçün.`],
              ['🔑 PIN', 'Yalnız şifrələnmiş formada saxlanılır — açıq mətndə heç yerdə yoxdur.'],
              // Since 04.12.2026 (audit P1-5, owner's answer «Bəli, adsız»): the scan's timings and the app's errors.
              ['📊 Texniki ölçmə (adsız)', 'Skanın hər addımının müddəti, telefon modeli, internet növü və tətbiq xətaları — adınız, yeriniz və şəkliniz olmadan. Tətbiqi zəif telefonlarda sürətləndirmək üçün; 90 gün saxlanılır.'],
            ]}
          />
        </Section>

        <Section title="Kim görür">
          <p>
            <b>İşlədiyiniz şirkətin</b> rəhbərliyi və filialınıza baxan menecer. Başqa şirkətlər
            sizin məlumatlarınızı görmür.
          </p>
          <p className="mt-2">
            Bundan əlavə, tətbiqin işləməsi üçün bir neçə texniki xidmət məlumatı emal edir — şəkillər{' '}
            <b>Cloudflare R2</b>-də saxlanılır, üz müqayisəsi <b>AWS Rekognition</b> ilə aparılır,
            bildirişlər <b>Web Push</b> ilə göndərilir, «Süni intellekt köməkçisi» çatının cavabları <b>OpenAI</b>{' '}
            vasitəsilə hazırlanır (çata yalnız yazdığınız mesaj və davamiyyət göstəriciləriniz gedir —
            şəkilləriniz getmir). Onlar məlumatı yalnız QRLog adından emal edir.
          </p>
          <p className="mt-2">Məlumatlarınız reklam üçün istifadə olunmur və satılmır.</p>
        </Section>

        <Section title="Şəkil çəkilməsi sizi narahat edirsə">
          Rəhbərinizlə danışın — şəkil tələbi ayrı-ayrı işçilər üçün ləğv edilə bilər. Bu halda
          girişiniz yenə lokasiya və cihaz yoxlaması ilə qeydə alınır.
        </Section>

        <Section title="Hüquqlarınız">
          <p>
            Öz məlumatlarınıza baxmaq, düzəltmək və ya silinməsini tələb etmək hüququnuz var. Əvvəlcə
            iş yerinizə müraciət edin — məlumatların idarəçisi işlədiyiniz şirkətdir.
          </p>
          <p className="mt-2">
            Hesabınızın silinməsi qaydası:{' '}
            <ExternalLink href="https://qrlog.az/hesab-silinmesi/">qrlog.az/hesab-silinmesi</ExternalLink>
          </p>
        </Section>

        <div className="rounded-3xl border border-slate-200 bg-white p-5 text-sm text-slate-600 shadow-sm">
          Bu səhifə qısa izahdır. Tam və rəsmi mətn:{' '}
          <ExternalLink href="https://qrlog.az/mexfilik/">Məxfilik Siyasəti</ExternalLink> — saxlanma
          müddətləri, təhlükəsizlik və əlaqə məlumatları orada yazılıb.
        </div>
      </main>
    </div>
  )
}

/** Opens outside the app: the policy of record lives on the website, not in this bundle. */
function ExternalLink({ href, children }: { href: string; children: React.ReactNode }) {
  return (
    <a
      href={href}
      target="_blank"
      rel="noopener noreferrer"
      className="font-semibold text-blue-600 underline underline-offset-4"
    >
      {children}
    </a>
  )
}

function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <section className="rounded-3xl border border-slate-100 bg-white p-5 shadow-sm">
      <h2 className="text-base font-bold text-slate-900">{title}</h2>
      <div className="mt-2 text-sm leading-relaxed text-slate-600">{children}</div>
    </section>
  )
}

function List({ items }: { items: [string, string][] }) {
  return (
    <ul className="space-y-2">
      {items.map(([label, body]) => (
        <li key={label}>
          <span className="font-semibold text-slate-800">{label}</span>
          <span className="block">{body}</span>
        </li>
      ))}
    </ul>
  )
}
