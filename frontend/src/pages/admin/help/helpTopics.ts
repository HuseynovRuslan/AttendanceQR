export interface HelpTopic {
  question: string
  /** The page it is done on (lib/panelAccess). A person who may not open that page does not see the question. */
  page: string
  /** What stands between « and » is written on the screen just so; a test looks every name up in the code. */
  steps: string[]
}

/** «Kömək»: what admins ask most, in the words of the buttons they have to press. */
export const HELP_TOPICS: HelpTopic[] = [
  {
    question: 'İşçi gəlib, amma skan edə bilməyib',
    page: 'employees',
    steps: [
      'Menyuda «İşçilər» səhifəsini açın və işçinin adına basın.',
      '«Son davamiyyət» kartında «+ Qeyd əlavə et» düyməsinə basın.',
      'Tarixi, giriş və çıxış saatını yazıb «Yarat» düyməsinə basın.',
    ],
  },
  {
    question: 'İşçi üzrlü səbəbdən gəlməyib',
    page: 'today',
    steps: [
      '«Bugünkü davamiyyət» səhifəsində işçinin statusunun yanındakı qələm işarəsinə basın.',
      '«Səbəb seçin» siyahısından səbəbi seçin, dərhal yadda qalır.',
      'Səhv seçmisinizsə, həmin siyahıda «Səbəbi sil» düyməsinə basın.',
    ],
  },
  {
    question: 'İşçi çıxışı qeyd etməyi unudub',
    page: 'open-records',
    steps: [
      '«Çıxışı unudulan günlər» səhifəsində işçinin sətrini tapın.',
      'Çıxış vaxtını yoxlayın və «Bağla» düyməsinə basın.',
      'Bir neçə sətri işarələyib «Seçilmişləri bağla» ilə birdən də bağlaya bilərsiniz.',
    ],
  },
  {
    question: 'İşçinin skanı niyə qəbul olunmayıb',
    page: 'problems',
    steps: [
      '«Problemlər» səhifəsini açın: rədd edilmiş skanlar orada yazılır.',
      'Sətirdə kim, nə vaxt və hansı səbəbdən olduğu görünür.',
    ],
  },
  {
    question: 'Yeni işçi necə əlavə olunur',
    page: 'employees',
    steps: [
      '«İşçilər» səhifəsində «İşçi əlavə et» düyməsinə basın.',
      'Məlumatları doldurun və yadda saxlayın.',
      'Müvəqqəti PIN-i və ya linki işçiyə verin. İlk girişdə öz PIN-ini təyin edəcək.',
    ],
  },
  {
    question: 'İşçi PIN-ini unudub',
    page: 'pin-resets',
    steps: [
      '«PIN sıfırlama» səhifəsində işçinin tələbini tapın.',
      '«PIN sıfırla» düyməsinə basın və yeni müvəqqəti PIN-i işçiyə deyin.',
      'Tələb yoxdursa, eyni düymə işçinin profilində də var.',
    ],
  },
  {
    question: 'İşçi telefonunu dəyişib',
    page: 'device-changes',
    steps: [
      'İşçi yeni telefondan skan edəndə tələb «Cihazlar» səhifəsinə düşür.',
      '«Gözləyən tələblər» siyahısında «Təsdiqlə» düyməsinə basın.',
    ],
  },
  {
    question: 'Məzuniyyət və ya icazə necə yazılır',
    page: 'leaves',
    steps: [
      '«Məzuniyyət / İcazə» səhifəsində işçini, növü və tarixləri seçin.',
      '«Əlavə et» düyməsinə basın.',
    ],
  },
  {
    question: 'Növbə və iş planı necə qurulur',
    page: 'schedules',
    steps: [
      '«Növbələr» səhifəsinin «Növbə şablonları» vərəqində «+ Yeni növbə» ilə iş saatlarını yazın.',
      '«Plan» vərəqində «Yeni plan» ilə kimin hansı gün işlədiyini seçin.',
    ],
  },
  {
    question: 'QR posteri necə çap olunur',
    page: 'locations',
    steps: [
      '«Filiallar» səhifəsində filialın yanındakı «Çap üçün QR» düyməsinə basın.',
      'Posteri çap edib girişin yanında asın.',
    ],
  },
  {
    question: 'Ayın tabeli və Excel faylı',
    page: 'tabel',
    steps: [
      '«Aylıq tabel» səhifəsində ayı və filialı seçin.',
      '«Çap et» və ya «Excel» düyməsinə basın.',
    ],
  },
  {
    question: 'Öz PIN-imi və bildirişlərimi dəyişmək',
    page: 'settings',
    steps: [
      'Menyunun aşağısında üç nöqtəyə basıb «Ayarlar» səhifəsini açın.',
      'PIN üçün «PIN-i dəyiş» düyməsinə basın.',
      'Bildirişləri «Bildirişlər» kartında seçib «Yadda saxla» düyməsinə basın.',
    ],
  },
]
