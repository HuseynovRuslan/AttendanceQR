// Tərcümə olunmayan sabitlər: domen, əlaqə, qiymətlər, müştəri və sektor siyahıları.
// Tərcümə olunan mətnlər src/i18n/ui.ts-dədir.
// Müştəri loqoları URL yox, IMPORT olunur: səhv fayl adı build-i dayandırır (CUSTOMERS-ə bax).
import type { ImageMetadata } from 'astro'
import bakiAbadliq from '../assets/images/customers/bakiabadliq.png'
import cleanFix from '../assets/images/customers/cleanfix.png'
import eastCaf from '../assets/images/customers/eastcaf.png'
import greenGarden from '../assets/images/customers/greengarden.png'
import setMedical from '../assets/images/customers/setmedicallogo.webp'
import peakyBlinders from '../assets/images/customers/peakyblinders.png'
// Bu üçü orijinal faylların şəffaf kənarları kəsilmiş surətidir (loqonun özünə toxunulmayıb).
// Orijinallar (Nazirliyin rəsmi loqosu, açıq fon üçün Garage44 və Liman) repoda saxlanmır.
import genclerIdman from '../assets/images/customers/gencler-idman-nazirliyi.webp'
import garage44 from '../assets/images/customers/garage44.webp'
import liman from '../assets/images/customers/liman.webp'

export const SITE = {
  name: 'QRLog',
  domain: 'qrlog.az',
  url: 'https://qrlog.az',
  // appUrl qəsdən yoxdur: marketinq saytında giriş keçidi olmur, bütün CTA-lar /elaqe/-yə aparır.
  email: 'info@qrlog.az',
  // Beynəlxalq formada; tel: linki (Footer, ContactBody) rəqəm və +-dan başqa hər şeyi silir.
  phone: '+994 50 600 16 55',
  // phone ilə eyni nömrə, lakin ayrıca saxlanılır; wa.me linkini whatsappUrl() qurur.
  whatsapp: '+994 50 600 16 55',
  address: 'Bakı, Azərbaycan',
  // Android tətbiqi (GooglePlayBadge.astro). iPhone üçün mağaza tətbiqi yoxdur, brauzerdən PWA işləyir.
  playStore: 'https://play.google.com/store/apps/details?id=az.qrlog.app',
  // Social links — the only place they live. Read by Footer, ContactBody and BaseLayout (JSON-LD sameAs).
  // Clean URLs only (no ?igsh= / ?utm_). labelKey/ariaKey are ui.ts keys — add them in all three languages.
  socials: [
    {
      key: 'instagram',
      url: 'https://www.instagram.com/qrlog.az/',
      handle: '@qrlog.az',
      labelKey: 'contact.instagram',
      ariaKey: 'social.instagram.aria',
    },
    {
      key: 'tiktok',
      url: 'https://www.tiktok.com/@qrlog.az',
      handle: '@qrlog.az',
      labelKey: 'contact.tiktok',
      ariaKey: 'social.tiktok.aria',
    },
    {
      key: 'linkedin',
      url: 'https://www.linkedin.com/company/qrlog/',
      handle: 'QRLog',
      labelKey: 'contact.linkedin',
      ariaKey: 'social.linkedin.aria',
    },
  ],
} as const

/** SITE.whatsapp üçün wa.me linki; `text` verilsə, çat açılanda hazır mesaj kimi yazılır. */
export function whatsappUrl(text?: string): string {
  // wa.me nömrəni yalnız rəqəmlərlə qəbul edir (+ və boşluqsuz).
  const digitsOnly = SITE.whatsapp.replace(/\D/g, '')
  const chatUrl = `https://wa.me/${digitsOnly}`

  if (!text) {
    return chatUrl
  }
  return `${chatUrl}?text=${encodeURIComponent(text)}`
}

// Qiymət işçi başına və aylıqdır, paketi işçi sayı seçir. Hər paket əlavə olaraq hər lokasiyaya
// ayda 5 ₼ ödəyir (i18n/ui.ts-də price.p*f2 və price.note — dəyişsə, ORADA da dəyişdir).
//   Start       1–10 işçi     4 ₼ / işçi / ay
//   Biznes      11–50 işçi    3.5 ₼ / işçi / ay   (featured — seçilmiş kart)
//   Korporativ  51–100 işçi   3 ₼ / işçi / ay
//   Enterprise  101+ işçi     fərdi (amount: null → ui.ts-dəki price.p4a mətni)
// `enabled` ana səhifədəki bölməni və footer linkini, `showPlans` plan cədvəlini göstərir
// (false = cədvəlin yerində price.quoteTitle kartı).
// Enterprise-ın razılaşdırılmış qiyməti backend-də Tenant.MonthlyPriceOverride-dadır; o yoxdursa, kod 101+ üçün də 3 ₼ hesablayır.
// DİQQƏT: hesab sistemi src/AttendanceQR.Domain/Pricing.cs eyni rəqəmlərlə hesablayır. Burada birini
// dəyişsən, Pricing.cs və PricingTests.cs-i də dəyiş, yoxsa müştəriyə saytdakından fərqli hesab kəsilər.
export const PRICING = {
  enabled: true,
  showPlans: true,
  // `featureCount` — ui.ts-də həmin plan üçün neçə price.p<id>f<n> açarı olduğu; Pricing.astro bu qədərini oxuyur.
  plans: [
    { id: 1, amount: '4 ₼', featured: false, featureCount: 3 },
    { id: 2, amount: '3.5 ₼', featured: true, featureCount: 3 },
    { id: 3, amount: '3 ₼', featured: false, featureCount: 3 },
    { id: 4, amount: null, featured: false, featureCount: 3 },
  ],
  // Kampaniya: istənilən ölçüdə şirkət üçün 0.99 ₼ / işçi / ay, filial haqqı yoxdur — backend-də Pricing.cs-dəki
  // «Xüsusi» paket (sahibin 05.12.2026 qərarı). Reklam bu qiyməti vəd edib sayta gətirir, ona görə sayt da
  // göstərir: Hero-da nişan (#pricing-ə aparır) və Qiymət bölməsində paketlərin üstündə kart. `show: false`
  // ikisini birdən gizlədir. Mətnlər ui.ts-dəki price.camp.* açarlarındadır.
  // `until` — kampaniyanın son günü (sahibin sözü, 26.12.2026: «ilin sonuna kimi»), həmin gün daxil, Bakı vaxtı.
  // O gün bitəndə nişan və kart özü gizlənir (bax: CAMPAIGN_ENDS_AT). Tarix ui.ts-dəki price.camp.until və
  // price.camp.heroUntil mətnlərində də yazılıb — kampaniya uzadılsa, üçünü də dəyişib saytı yenidən build edin.
  campaign: { show: true, until: '2026-12-31' },
} as const

const DAY_MS = 24 * 60 * 60 * 1000

/**
 * Kampaniyanın bitdiyi an (ms): `until` gününün sonu, Bakı vaxtı (UTC+4, yay vaxtı yoxdur).
 * Sayt statikdir, ona görə iki yerdə yoxlanır: build zamanı (CAMPAIGN_LIVE — keçibsə heç çəkilmir) və
 * brauzerdə (Hero və Pricing-dəki kiçik skript — build-dən sonra keçəndə [data-campaign]-ı silir). Beləcə
 * 1 yanvarda saytı yenidən build etməyə ehtiyac qalmır.
 */
export const CAMPAIGN_ENDS_AT = Date.parse(`${PRICING.campaign.until}T00:00:00+04:00`) + DAY_MS

/** Kampaniya bu build-də çəkilirmi: açıqdır və bitmə anı hələ gəlməyib. */
export const CAMPAIGN_LIVE: boolean = PRICING.campaign.show && Date.now() < CAMPAIGN_ENDS_AT

// «Rəqəmlərlə» zolağı (Stats.astro). Rəqəmlər super admin panelindən götürülüb (2026-10-13), burada
// DƏQİQ yazılır; Stats.astro onları aşağı yuvarlaqlaşdırıb «+» ilə göstərir (1 069 → «1 000+»),
// yəni sayt real rəqəmdən çox göstərmir.
// Yeniləmək: rəqəmləri panelə görə dəyiş, `updatedAt`-i həmin günün tarixi et, saytı yenidən build et.
// `show: false` zolağı gizlədir; rəqəmlərdən biri null/0 olsa, Stats.astro heç nə göstərmir.
// Tip açıq yazılıb (`as const` yox), çünki sahələr `null` ola bilər.
export const STATS: {
  show: boolean
  companies: number | null
  employees: number | null
  locations: number | null
  dailyCheckins: number | null
  updatedAt: string
} = {
  show: true,
  companies: 5, // aktiv şirkətlər
  employees: 1069, // aktiv işçilər, bütün şirkətlər üzrə
  locations: 89, // filiallar
  dailyCheckins: 556, // bir iş günündə gələn işçilər (İcmal → «gəlib»)
  updatedAt: '2026-10-13', // rəqəmlərin götürüldüyü gün (YYYY-MM-DD)
}

// QRLog-u işlədən şirkətlər (Trust.astro). Adı yalnız şirkətin təsdiqi ilə çəkilir: ilk üçü qrupa
// aiddir və sahibkar 2026-07-24-də razılıq verib. Yeni ad əlavə etməzdən əvvəl eyni razılıq alınmalıdır.
// Yazılış şirkətlərin özünündür ("EastCaf", "EastCafe" yox).
// `logo` URL yox, import-dur (Trust.astro onu <Image /> ilə çəkir). Fon şəffaf olmalıdır və loqo AÇIQ fonda
// oxunmalıdır: arxasında kart yoxdur, ağ yazılı loqo itir. Loqosu olmayan şirkət adı ilə yazı kimi göstərilir.
// Ölçü avtomatikdir: Trust.astro hər loqonun hündürlüyünü en/hündürlük nisbətindən hesablayır (enli yazı-loqo
// alçaq, dairəvi nişan hündür durur, hamısı təxminən eyni sahə tutur). `logoScale` yalnız gözlə düzəliş üçündür:
// 1 (və ya yazılmasa) = avtomatik ölçü, 0.92 = 8% kiçik (ağır, dolu dairə), 1.08 = 8% böyük (incə xətli loqo).
// Yeni şirkəti əvvəl logoScale-siz əlavə edin, yalnız zolaqda gözə ağır/yüngül görünsə düzəldin.
// Sıra zolaqdakı sıradır; dairəvi loqoları və tünd loqoları yan-yana qoymamağa çalışın
// (zolaq dövr edir: sonuncudan sonra birinci gəlir).
export interface Customer {
  /** Sabit, təkrarlanmayan açar. */
  key: string
  /** Şirkətin öz yazılışı. Ekran oxuyucu loqonun yerinə bu adı oxuyur. */
  name: string
  logo?: ImageMetadata
  /** Avtomatik ölçüyə gözlə düzəliş: 1 = dəyişiklik yoxdur. */
  logoScale?: number
}

export const CUSTOMERS: { show: boolean; items: Customer[] } = {
  show: true,
  items: [
    { key: 'c1', name: 'Bakı Abadlıq Xidməti', logo: bakiAbadliq },
    { key: 'c2', name: 'CleanFix', logo: cleanFix },
    { key: 'c3', name: 'EastCaf', logo: eastCaf, logoScale: 0.92 },
    { key: 'c5', name: 'SET Medical', logo: setMedical, logoScale: 1.08 },
    { key: 'c4', name: 'Green Garden', logo: greenGarden },
    { key: 'c8', name: 'Garage44', logo: garage44, logoScale: 1.12 },
    { key: 'c6', name: 'Peaky Blinders by Grace', logo: peakyBlinders, logoScale: 1.1 },
    { key: 'c7', name: 'Gənclər və İdman Nazirliyi', logo: genclerIdman, logoScale: 1.06 },
    { key: 'c9', name: 'Liman Pub & Restaurant', logo: liman, logoScale: 1.1 },
  ],
}

// QRLog-un işləndiyi sahələr; qəsdən müştəri adları deyil (ad çəkmək razılıq tələb edir).
export const TRUST_SECTORS = [
  'Təmizlik & abadlıq',
  'Kafe & restoran',
  'Mağaza şəbəkələri',
  'Tikinti',
  'İdarə & qurumlar',
  'Xidmət sahələri',
] as const

// Yalnız real müştəri sitatları, müəllifin icazəsi ilə. Siyahı boşdursa, bölmə heç nə göstərmir.
//   { quote: '…', name: 'Ad Soyad', role: 'Vəzifə, şirkət', initial: 'A', color: '#1E63E9' }
export const TESTIMONIALS: {
  quote: string
  name: string
  role: string
  initial: string
  color: string
}[] = []
