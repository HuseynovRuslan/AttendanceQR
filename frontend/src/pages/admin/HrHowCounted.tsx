import { IconChevronDown } from '../../components/icons'

/**
 * «Necə hesablanır?» — what the HR figures mean, folded away (HR Faza 1A, UX pass of 29.12.2026). The screens say the
 * figure and the day it was counted on; the rules behind it — calendar time, never added to prior service, the work
 * year from the anniversary — are one tap away instead of a paragraph read on every visit.
 *
 * The same <details> as the hourly-leave page's «Hesabata necə təsir edir?» (.hl-help): it opens with a tap, the
 * keyboard and a screen reader as it is, which a hover tooltip on a phone would not.
 */
export function HrHowCounted({ onCard = false }: { onCard?: boolean }) {
  return (
    <details className="hl-help hrp-help">
      <summary>Necə hesablanır? <IconChevronDown aria-hidden="true" /></summary>
      <ul>
        <li>
          Şirkətdə müddət işə qəbul tarixindən bu günədək — işdən çıxıbsa, çıxma tarixinədək — təqvim günləri ilə
          sayılır, hər iki gün daxil.
        </li>
        <li>Bu, məzuniyyət hüququ verən staj deyil və əvvəlki iş stajı ilə toplanmır — ikisi ayrıca göstərilir.</li>
        <li>
          İş ili işə qəbul tarixinin ildönümündən başlayır; 29 fevral adi ildə 28 fevral sayılır. Məlumat xarakterlidir.
        </li>
        <li>Deaktiv hesab işdən çıxmaq demək deyil — bunu yalnız işdən çıxma tarixi göstərir.</li>
        {onCard ? (
          <li>Tarixlər yuxarıdakı «Əmək müddəti» kartında dəyişdirilir.</li>
        ) : (
          <li>
            «Məlumatı natamam» — işə qəbul tarixi yoxdur, tarixlər bir-birinə ziddir və ya əvvəlki iş stajı məlum deyil.
          </li>
        )}
      </ul>
    </details>
  )
}
