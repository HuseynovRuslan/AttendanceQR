import type { Dict } from '../translate'

/** «Cihazlar» and «PIN sıfırlama». */
export const devices: Dict = {
  'Gözləyən tələb yoxdur': ['Ожидающих запросов нет', 'No waiting requests'],
  'Təsdiq alınmadı': ['Не удалось одобрить', 'Could not approve'],
  'Ortaq telefonlar': ['Общие телефоны', 'Shared phones'],
  'Bir telefonda bir neçə işçinin hesabı. Telefonu olmayanlar üçün nəzərdə tutulub — amma bu işçilər üçün «bir telefon, bir işçi» qoruması işləmir, ona görə burada görünür': ['Аккаунты нескольких сотрудников на одном телефоне. Это для тех, у кого телефона нет, но защита «один телефон — один сотрудник» для них не действует, поэтому они видны здесь', 'Several employees’ accounts on one phone. It is meant for people without a phone, but the “one phone, one employee” protection does not work for them, so they are listed here'],
  'Telefon itib — hamısını ayır': ['Телефон потерян — отвязать всех', 'Phone lost: unlink everyone'],
  'Ortaq telefon icazəsi var': ['Общий телефон разрешён', 'Shared phone allowed'],
  'Ortaq cihaz siyahısı yüklənmədi': ['Список общих телефонов не загрузился', 'The list of shared phones did not load'],
  'Ləğv edilmədi': ['Не удалось отвязать', 'Could not unlink'],
  'Bağlı cihazlar': ['Привязанные устройства', 'Linked devices'],
  'Necə bağlanıb': ['Как привязано', 'How it was linked'],
  'Son istifadə': ['Последнее использование', 'Last used'],
  'Aktivləşdirmə': ['Активация', 'Activation'],
  'Admin təsdiqi': ['Одобрено админом', 'Approved by an admin'],
  'Avtomatik bağlanan cihaz yoxdur': ['Автоматически привязанных устройств нет', 'No automatically linked devices'],
  'Köhnə': ['Старый', 'Old'],
  'Son 30 gündə': ['За последние 30 дней', 'In the last 30 days'],
  'dəfə yeni telefon kimi gəlib — çox güman ki, telefon tətbiqi yadda saxlamır. Təsdiqləsəniz, növbəti yeni telefonlar posterin yanında özü qəbul olunacaq. İşçiyə deyin: tətbiqi həmişə ana ekrandakı ikondan açsın, gizli rejimdə açmasın': ['раз пришёл как новый телефон — скорее всего, телефон не запоминает приложение. Если подтвердите, следующие новые телефоны рядом с постером примутся сами. Скажите сотруднику: открывать приложение только с иконки на главном экране, не в режиме инкогнито', 'times it came as a new phone — most likely the phone does not remember the app. If you approve, the next new phones next to the poster are accepted by themselves. Tell the employee to open the app from the icon on the home screen, never in private mode'],
  '"{a}" — {n} hesabın hamısı bu cihazdan ayrılsın?': ['«{a}» — отвязать от этого устройства все аккаунты ({n})?', '“{a}” — detach all {n} accounts from this device?'],
  'Telefon itibsə bunu edin. Heç kim hesabdan ÇIXMIR — yalnız bu telefondan skan bağlanır': ['Сделайте это, если телефон потерян. Из аккаунта никто НЕ ВЫЙДЕТ — закроется только отметка с этого телефона', 'Do this if the phone is lost. Nobody is signed OUT — only scanning from this phone is closed'],
  'İCAZƏSİ YOXDUR — qayda qoyulmazdan əvvəldən qalıb': ['РАЗРЕШЕНИЯ НЕТ — осталось с того времени, когда правила ещё не было', 'NO PERMISSION — left from before the rule existed'],
  'Cihaz siyahısı yüklənmədi': ['Список устройств не загрузился', 'The list of devices did not load'],
  '{a} — "{b}" ləğv edilsin? Bu cihaz bir daha avtomatik bağlanmayacaq; yalnız admin təsdiqi ilə qayıda bilər': ['{a} — отозвать «{b}»? Устройство больше не привяжется само; вернуть его сможет только админ', '{a} — revoke “{b}”? The device will not be linked by itself again; only an admin can bring it back'],
  'Yalnız avtomatik bağlananlar': ['Только привязанные автоматически', 'Only the ones linked automatically'],
  'Bir işçidə bir neçə cihaz normaldır — Safari və tətbiq ayrı sayılır. Tanımadığın cihazı ləğv et': ['Несколько устройств у одного сотрудника — это нормально: Safari и приложение считаются отдельно. Незнакомое устройство отзовите', 'Several devices for one employee are normal — Safari and the app count separately. Revoke a device you do not recognise'],
}
