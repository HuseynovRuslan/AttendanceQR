import type { Lang } from './languages'
import type { Translate } from './translate'

/** Texts that are not between tags but are read all the same. «data-label» names a cell when a table is drawn as cards. */
const ATTRIBUTES = ['title', 'placeholder', 'aria-label', 'alt', 'data-label']
/** What somebody types is theirs, and the other two are not words. */
const LEAVE_ALONE = 'textarea, script, style'

/** One text on the screen: the Azerbaijani that React wrote, and what stands there instead. */
interface Shown {
  az: string
  now: string
}

/**
 * Shows the panel in another language by changing the words on the screen, after React has written them and before the
 * browser paints. The pages stay Azerbaijani and know nothing about it, so a new page needs only its lines in dict/.
 * A word with two meanings says which one it has: <span data-words="Hesabdan çıxış">Çıxış</span>.
 * Returns the function that puts everything back.
 */
export function showPageIn(lang: Lang, translate: Translate): () => void {
  const texts = new WeakMap<Node, Shown>()
  const attributes = new WeakMap<Element, Map<string, Shown>>()

  /** The new text, or null when nothing is to be written: unknown words, or our own change coming back. */
  function next(az: string, before: Shown | undefined, words = az): string | null {
    if (az === before?.now) return null
    const now = translate(words)
    return now === words ? null : now
  }

  function changeText(node: Text) {
    const parent = node.parentElement
    if (!parent || parent.closest(LEAVE_ALONE)) return
    // An option without a value sends its own words to the server.
    if (parent instanceof HTMLOptionElement && !parent.hasAttribute('value')) return
    const now = next(node.data, texts.get(node), parent.dataset.words)
    if (now === null) return
    texts.set(node, { az: node.data, now })
    node.data = now
  }

  function changeAttribute(element: Element, name: string) {
    const az = element.getAttribute(name)
    if (!az) return
    const known = attributes.get(element) ?? new Map<string, Shown>()
    const now = next(az, known.get(name))
    if (now === null) return
    attributes.set(element, known.set(name, { az, now }))
    element.setAttribute(name, now)
  }

  function changeAll(root: Node) {
    if (root instanceof Text) return changeText(root)
    if (!(root instanceof Element)) return
    forEachTextAndElement(root, changeText, (element) => ATTRIBUTES.forEach((name) => changeAttribute(element, name)))
  }

  function putBack() {
    forEachTextAndElement(document.body, (node) => {
      const shown = texts.get(node)
      if (shown && node.data === shown.now) node.data = shown.az
      texts.delete(node)
    }, (element) => {
      attributes.get(element)?.forEach(({ az, now }, name) => {
        if (element.getAttribute(name) === now) element.setAttribute(name, az)
      })
      attributes.delete(element)
    })
  }

  const watcher = new MutationObserver((changes) => {
    for (const change of changes) {
      if (change.type === 'childList') change.addedNodes.forEach(changeAll)
      else if (change.type === 'attributes') changeAttribute(change.target as Element, change.attributeName!)
      else changeText(change.target as Text)
    }
  })

  function start() {
    changeAll(document.body)
    watcher.observe(document.body, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: ATTRIBUTES })
  }
  function stop() {
    watcher.disconnect()
    putBack()
  }

  // Paper goes to people outside the panel: it is always printed in Azerbaijani.
  window.addEventListener('beforeprint', stop)
  window.addEventListener('afterprint', start)
  const putBackQuestions = translateQuestions(translate)
  document.documentElement.lang = lang
  start()

  return () => {
    window.removeEventListener('beforeprint', stop)
    window.removeEventListener('afterprint', start)
    putBackQuestions()
    document.documentElement.lang = 'az'
    stop()
  }
}

function forEachTextAndElement(root: Element, onText: (node: Text) => void, onElement: (element: Element) => void) {
  onElement(root)
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT)
  while (walker.nextNode()) {
    const node = walker.currentNode
    if (node instanceof Text) onText(node)
    else onElement(node as Element)
  }
}

/** The browser's own question windows are not on the page, so their text is translated on its way there. */
function translateQuestions(translate: Translate): () => void {
  const { confirm, alert } = window
  window.confirm = (text) => confirm.call(window, translate(text ?? ''))
  window.alert = (text) => alert.call(window, translate(String(text ?? '')))
  return () => { Object.assign(window, { confirm, alert }) }
}
