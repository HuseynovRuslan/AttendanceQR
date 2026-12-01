import type { SuperTenant } from '../../../api/admin'

/** What the server answers with, as the operator reads it. Unmapped codes fall back to the caller's text. */
export const TENANT_ERRORS: Record<string, string> = {
  NotSuperAdmin: 'İcazəniz yoxdur',
  Forbidden: 'Bu əməliyyat üçün icazəniz yoxdur',
  SlugInvalid: 'Ünvan yalnız kiçik hərf, rəqəm və tire ola bilər (2–20 simvol)',
  SlugReserved: 'Bu ünvan sistem üçün ayrılıb — başqasını seçin',
  SlugTaken: 'Bu ünvan artıq istifadə olunur',
  ConfirmMismatch: 'Yazdığınız ad şirkətin adı ilə üst-üstə düşmür',
  TenantHasHistory: 'Bu şirkətdə davamiyyət tarixçəsi var — silinmir, passiv edin',
  TenantIsActive: 'Əvvəlcə şirkəti passiv edin',
  TenantHasInvoices: 'Bu şirkətə hesab kəsilib — silinmir',
  TenantHasOperator: 'Bu şirkətin içində operator hesabı var',
  PhoneAlreadyExists: 'Bu nömrə həmin şirkətdə artıq istifadə olunur',
  EmailAlreadyExists: 'Bu e-poçt həmin şirkətdə başqa hesabda istifadə olunur',
  NoLocation: 'Şirkətdə aktiv filial yoxdur',
  TargetNotFound: 'Bu işçi tapılmadı və ya deaktivdir',
  TargetNotImpersonable: 'Yalnız admin və menecer kimi daxil olmaq olar',
  AdminPhoneInvalid: 'Telefon nömrəsi yanlışdır',
  AdminPinInvalid: 'PIN 4 rəqəm olmalıdır',
  AdminPinTooWeak: 'Bu PIN çox sadədir — 1234, 0000, 1212 kimi PIN-lər qəbul edilmir',
  TenantNotFound: 'Şirkət tapılmadı',
  CannotDisableOwnTenant: 'Öz şirkətinizi passiv edə bilməzsiniz — panelə girişiniz bağlanardı',
  TenantInactive: 'Şirkət passivdir — əvvəlcə aktiv edin',
  NoAdmin: 'Bu şirkətdə aktiv admin yoxdur',
  CannotImpersonateSelf: 'Öz hesabınıza daxil ola bilməzsiniz',
  CannotImpersonateOperator: 'Operator hesabı kimi daxil olmaq olmaz — müştərinin öz hesabını seçin',
  NoImpersonableAdmin: 'Bu şirkətdə yalnız operator adminlər var — əvvəlcə müştərinin öz adminini yaradın',
  TaxIdInvalid: 'VÖEN 10 rəqəmdən ibarət olmalıdır',
  IndustryInvalid: 'Fəaliyyət sahəsi siyahıdan seçilməlidir',
  ContactEmailInvalid: 'Düzgün e-poçt ünvanı daxil edin',
  ContactPhoneInvalid: 'Telefon nömrəsi yanlışdır',
  NameRequired: 'Şirkətin adını daxil edin',
  NoContactEmail: 'Şirkətin məsul şəxsinin e-poçtu yoxdur — əvvəlcə «Redaktə et» ilə əlavə edin',
  InviteAlreadyAccepted: 'Məsul şəxs dəvəti artıq qəbul edib — PIN-i «İstifadəçilər» bölməsindən sıfırlayın',
  NothingSelected: 'Heç bir şirkət seçilməyib',
  TooMany: 'Bir dəfəyə çox şirkət seçilib',
  TextTooLong: 'Mətn çox uzundur',
  PlanInvalid: 'Plan yanlışdır',
}

export function errorCodeOf(data: unknown): string {
  return data && typeof data === 'object' && 'error' in data ? String((data as { error: unknown }).error) : ''
}

export function errorText(data: unknown, fallback: string): string {
  return TENANT_ERRORS[errorCodeOf(data)] ?? fallback
}

/** Why an invitation did not go — said in the operator's words. */
export const INVITE_REASON: Record<string, string> = {
  NotConfigured: 'Serverdə e-poçt göndərişi qurulmayıb.',
  SendFailed: 'E-poçt serveri məktubu qəbul etmədi.',
  TenantInactive: 'Şirkət passivdir — aktiv edildikdən sonra «Dəvəti göndər» ilə göndərin.',
}

/** The fields both the list row and the details screen carry — what the dialogs need. */
export type TenantRef = Pick<SuperTenant,
  'id' | 'displayName' | 'isActive' | 'hasAdmin' | 'employeeCount' | 'locationCount' | 'plan' | 'maxEmployees'
  | 'maxLocations' | 'monthlyPriceOverride' | 'trialEndsAtUtc' | 'disabledFeatures' | 'taxId' | 'industry'
  | 'contactName' | 'contactEmail' | 'contactPhone'>

/** The text a responsible person needs to sign in — what «Məlumatları kopyala» puts on the clipboard. */
export function handoverText(loginUrl: string, identifier: string, pin: string): string {
  return `Giriş: ${loginUrl}\nGiriş adı: ${identifier}\nMüvəqqəti PIN: ${pin}\n(ilk girişdə öz PIN-inizi təyin edəcəksiniz)`
}

export const LOGIN_URL = 'https://app.qrlog.az'

/**
 * The sidebar's «Şirkətlər» count and the global search belong to the shell, the changes to the pages. A page
 * that creates, deletes or reloads companies says so with this event and the shell re-reads them; `list` saves
 * it the request when the page already holds the fresh list.
 */
export const TENANTS_CHANGED = 'opx:tenants-changed'

export function announceTenantsChanged(list?: SuperTenant[]) {
  window.dispatchEvent(new CustomEvent<SuperTenant[] | undefined>(TENANTS_CHANGED, { detail: list }))
}
