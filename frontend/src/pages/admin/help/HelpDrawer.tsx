import { useState } from 'react'
import { Link } from 'react-router-dom'
import { useAccess } from '../../../auth/AccessContext'
import { useAuth } from '../../../auth/AuthContext'
import { IconChevronDown, IconX } from '../../../components/icons'
import { IconWhatsApp } from '../../../components/panelIcons'
import { canOpen } from '../../../lib/panelAccess'
import { matchesSearch } from '../../../lib/searchFold'
import { useModal } from '../useModal'
import { asShown } from '../lang/useLanguage'
import { HELP_TOPICS, type HelpTopic } from './helpTopics'
import { whatsAppLink } from './support'
import './help.css'

const VERSION = typeof __BUILD_ID__ === 'string' ? __BUILD_ID__ : 'dev'
/** The public contact page: every other way to reach us. */
const CONTACT_PAGE = 'https://qrlog.az/elaqe'

/** «Kömək»: short answers to the everyday questions, only about pages this person may open. */
export function HelpDrawer({ onClose }: { onClose: () => void }) {
  const { role } = useAuth()
  const { access } = useAccess()
  const [search, setSearch] = useState('')
  const drawer = useModal<HTMLElement>(onClose)
  const found = HELP_TOPICS.filter(({ page, question, steps }) => canOpen(page, role, access) && matchesSearch(search, ...[question, ...steps].flatMap((text) => [text, asShown(text)])))

  return (
    <>
      <div className="acc-backdrop panel-drawer-back" onClick={onClose} aria-hidden="true" />
      <aside ref={drawer} tabIndex={-1} className="acc-drawer panel-drawer" role="dialog" aria-modal="true" aria-labelledby="help-title">
        <div className="acc-drawer-head">
          <div>
            <h2 className="acc-drawer-title" id="help-title">Kömək</h2>
            <p className="acc-drawer-sub">Gündəlik işlər addım-addım</p>
          </div>
          <button type="button" className="acc-close" onClick={onClose} aria-label="Bağla"><IconX /></button>
        </div>
        <div className="acc-drawer-body">
          <input className="inp" type="search" value={search} onChange={(event) => setSearch(event.target.value)} placeholder="Sualı axtar" aria-label="Sualı axtar" />
          {found.length > 0
            ? <div className="help-topics">{found.map((topic) => <Topic key={topic.question} topic={topic} onLeave={onClose} />)}</div>
            : <p className="help-none">Belə sual yoxdur. Başqa sözlə axtarın.</p>}
          <p className="help-note">Yazılan düymə sizdə görünmürsə, rolunuzda həmin hüquq yoxdur. Şirkətinizin admininə müraciət edin.</p>
        </div>
        <div className="acc-drawer-foot help-foot">
          <p className="help-note">Cavab tapmadınız? Bizə yazın və bu kodu göstərin: {VERSION}</p>
          <div className="help-ways">
            <a className="btn" href={CONTACT_PAGE} target="_blank" rel="noopener noreferrer">Dəstəyə yaz</a>
            <a className="btn" href={whatsAppLink(`Salam! QRLog panelində kömək lazımdır. Kod: ${VERSION}`)} target="_blank" rel="noopener noreferrer">
              <IconWhatsApp /> WhatsApp
            </a>
          </div>
        </div>
      </aside>
    </>
  )
}

function Topic({ topic: { question, page, steps }, onLeave }: { topic: HelpTopic; onLeave: () => void }) {
  return (
    <details className="help-topic" name="help">
      <summary>{question}<IconChevronDown /></summary>
      <div className="help-answer">
        <ol>{steps.map((step) => <li key={step}>{withNamesMarked(step)}</li>)}</ol>
        <Link className="btn btn-sm" to={`/admin/${page}`} onClick={onLeave}>Səhifəni aç</Link>
      </div>
    </details>
  )
}

/** The names of buttons and pages, «…», stand out from the rest of the step. */
function withNamesMarked(step: string) {
  return step.split(/(«[^»]+»)/).map((part, index) => (part.startsWith('«') ? <b key={index}>{part}</b> : part))
}
