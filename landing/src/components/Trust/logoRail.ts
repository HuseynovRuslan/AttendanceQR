/*
 * Müştəri loqoları zolağı (Trust.astro). Zolaq hər ekran enində Splide AutoScroll ilə sağdan sola sonsuz
 * axır (2026-12-05 qərarı: desktopda da axsın). Axın bu hallarda dayanır: bölmə ekranda deyil, tab gizlidir,
 * siçan zolağın üstündədir, düymə fokusdadır və ya istifadəçi düymə ilə dayandırıb (bu, hover-dən,
 * fokusdan və ekrana qayıdışdan sonra da qalır). prefers-reduced-motion olanda zolaq heç axmır.
 * Düymə daim görünmür (Trust.astro-nun CSS-i): siçanda hover-də, klaviaturada fokusda, toxunuşda isə
 * barmaq zolağa dəyəndən sonra bir neçə saniyə görünür (bunu aşağıdakı showToggleBriefly edir).
 */
import Splide from '@splidejs/splide'
import type { Options } from '@splidejs/splide'
import { AutoScroll } from '@splidejs/splide-extension-auto-scroll'
import { ScrollTrigger } from '../../scripts/motion/gsap'

const RAIL_ID = 'cust-rail'
// Sürət saniyədə piksellə verilir: AutoScroll hər kadrda `speed` qədər sürüşür, ona görə 120 Hz ekranda
// eyni rəqəm iki dəfə sürətli gedərdi. 32 px/s = 60 Hz-də ~0.53 piksel/kadr: sakit, reklam lentindən yavaş.
const SPEED_PX_PER_SECOND = 32
const FRAMES_TO_MEASURE = 20 // ekranın kadr müddətini ölçmək üçün nümunə sayı
// Ölçülən kadr müddətinin ağlabatan sərhədləri (ms). 4 ms-dən qısa (240 Hz-dən sürətli ekran yoxdur) ölçmə
// xətasıdır. 34 ms = 30 kadr/s: iPhone «enerjiyə qənaət» rejimində Safari bu qədərə endirir; daha uzun
// rəqəm (məs. vaxtı kobudlaşdıran məxfilik rejimi) zolağı həddən artıq sürətləndirməsin.
const MIN_FRAME_MS = 4
const MAX_FRAME_MS = 34
const FALLBACK_FRAME_MS = 1000 / 60
const RESIZE_DELAY_MS = 200 // pəncərənin ölçüsü dəyişməyi bitəndən sonra bir dəfə yenidən hesablanır
const REDUCED_MOTION_QUERY = '(prefers-reduced-motion: reduce)'
const SPARE_CLONES = 1 // sərbəst sürüşdürmədə (drag) dövrün tikişi görünməsin deyə bir ehtiyat nüsxə
const LOADER_LOCK_CLASS = 'qrl-lock' // PageLoader.astro: loader ekrandadırsa <html>-də olur
// Barmaq zolağa toxunandan sonra düymə bu qədər görünür: oxuyub basmağa çatsın, sonra yenə gizlənsin.
const TOGGLE_VISIBLE_AFTER_TOUCH_MS = 3000

interface Rail {
  root: HTMLElement
  toggle: HTMLButtonElement
  slider: Splide | null
  /** İstifadəçi düymə ilə dayandırıb. Hover, fokus və ekrana qayıdış bunu ləğv etmir. */
  pausedByUser: boolean
  /** Bölmə ekranda görünür (ScrollTrigger yazır). */
  inView: boolean
  /** Bu ekranda bir kadrda neçə piksel sürüşmək lazımdır. */
  pxPerFrame: number
  /** Son hesablamadakı pəncərə eni: telefonda ünvan zolağı yalnız hündürlüyü dəyişir, onu saymırıq. */
  lastWidth: number
  /** Toxunuşdan sonra düyməni gizlədən taymer. */
  toggleTimer: number
}

// Ekranın bir kadrının müddəti (ms): 60 Hz-də ~16.7, 120 Hz-də ~8.3.
// Loader getdikdən sonra da Hero-nun giriş animasiyası gedir: bəzi kadrlar gecikir (iki-üç kadr müddəti).
// Gecikmə intervalı yalnız UZADA bilər, qısalda bilməz, ona görə ən QISA interval ekranın əsl tezliyidir.
// Ortanca götürsəydik, ağır yüklənmədə 60 Hz ekran 30 Hz kimi ölçülər, zolaq iki dəfə sürətli axardı.
function measureFrameMs(): Promise<number> {
  return new Promise(function (resolve) {
    let shortest = Infinity
    let previousTime = 0
    let framesLeft = FRAMES_TO_MEASURE

    function onFrame(time: number): void {
      const duration = time - previousTime
      if (previousTime > 0 && duration >= MIN_FRAME_MS) {
        shortest = Math.min(shortest, duration)
      }
      previousTime = time
      framesLeft -= 1

      if (framesLeft > 0) {
        requestAnimationFrame(onFrame)
        return
      }
      if (shortest === Infinity) {
        resolve(FALLBACK_FRAME_MS) // heç bir etibarlı ölçmə alınmadı
        return
      }
      resolve(Math.min(shortest, MAX_FRAME_MS))
    }

    requestAnimationFrame(onFrame)
  })
}

// PageLoader.astro loader ekrandan getməyə başlayanda <html>-dən qrl-lock sinfini götürür.
// Sinif onsuz da yoxdursa (məs. səhifə geri/irəli düyməsi ilə yaddaşdan açılıb), dərhal davam edir.
function whenLoaderGone(): Promise<void> {
  const root = document.documentElement
  return new Promise(function (resolve) {
    if (!root.classList.contains(LOADER_LOCK_CLASS)) {
      resolve()
      return
    }
    const observer = new MutationObserver(function () {
      if (!root.classList.contains(LOADER_LOCK_CLASS)) {
        observer.disconnect()
        resolve()
      }
    })
    observer.observe(root, { attributes: true, attributeFilter: ['class'] })
  })
}

// CSS dəyişənini (məs. --logo-gap: 60px) rəqəm kimi oxuyur. Dəyər Trust.astro-nun <style>-ındadır.
function readCssPx(element: HTMLElement, name: string): number {
  const value = getComputedStyle(element).getPropertyValue(name)
  return parseFloat(value) || 0
}

// Hər loqonun öz eni, boşluqsuz. Nüsxələr sayılmır. offsetWidth hover-dəki scale-i saymır, ölçü sabit qalır;
// şəkil hələ yüklənməyibsə də düzgündür, çünki <img>-də width/height atributları var.
function logoWidths(rail: Rail): number[] {
  const logos = rail.root.querySelectorAll<HTMLElement>('.cust-slide:not(.splide__slide--clone) > *')
  return Array.from(logos, function (logo) {
    return logo.offsetWidth
  })
}

// Zolaq yalnız «hərəkəti azalt» ayarı olan istifadəçidə axmır: onda loqolar CSS ilə sətirlərə bükülür.
function shouldMove(): boolean {
  return !window.matchMedia(REDUCED_MOTION_QUERY).matches
}

// Splide sonsuz dövr üçün siyahının hər iki tərəfinə nüsxə qoyur. Nüsxələr görünən eni örtməlidir, yoxsa
// dövrün tikişində boş yer görünür. Splide-ın standartı (bütün loqolar) çox ola bilər: lazım olan qədəri sayılır.
// Ən dar loqolardan başlanır: istənilən ardıcıl loqolar ən darlardan az yer tutmur, ona görə say hər yerdə çatır.
// Loqo az, ekran geniş olanda bütün dəst görünən eni örtmür: onda siyahı başdan yenidən sayılır
// (Splide nüsxə sayı loqo sayından çox olanda siyahını özü təkrarlayır).
function countClones(widths: number[], gap: number, visibleWidth: number): number {
  const narrowestFirst = [...widths].sort(function (a, b) {
    return a - b
  })
  let covered = 0
  let count = 0
  while (covered < visibleWidth && narrowestFirst.length > 0) {
    const width = narrowestFirst[count % narrowestFirst.length]
    covered += width + gap
    count += 1
  }
  return count + SPARE_CLONES
}

function buildOptions(rail: Rail): Options {
  const gap = readCssPx(rail.root, '--logo-gap')
  return {
    type: 'loop', // sonsuz dövr: sonuncu loqodan sonra yenidən birinci gəlir
    clones: countClones(logoWidths(rail), gap, rail.root.clientWidth),
    autoWidth: true, // slaydın eni CSS-dən gəlir: loqo + iki yanındakı padding (boşluq)
    drag: 'free', // siçan və barmaqla sərbəst sürüşdürmə, loqo yerinə "oturmur"
    snap: false,
    arrows: false, // ox, nöqtələr və klaviatura qəsdən yoxdur: zolaq özü axır, idarə bir düymədir
    pagination: false,
    keyboard: false,
    slideFocus: false, // loqolar link deyil, Tab onların üstündə dayanmamalıdır
    live: false, // zolaq ekran oxuyucudan gizlidir (adlar ayrıca siyahıdadır), elan ediləsi bir şey yoxdur
    role: '', // eyni səbəbdən «region/karusel» rolu verilmir
    i18n: { carousel: '', slide: '' },
    autoScroll: {
      speed: rail.pxPerFrame,
      autoStart: false, // syncPlayback başladır: yalnız bölmə ekranda olanda
      pauseOnHover: true,
      pauseOnFocus: true,
    },
  }
}

// Axın yalnız hər üç şərt ödənəndə gedir. AutoScroll özü hover və fokusda dayanır; bu funksiya qalanlarına baxır.
function syncPlayback(rail: Rail): void {
  const autoScroll = rail.slider?.Components.AutoScroll
  if (!autoScroll) {
    return
  }
  const canPlay = rail.inView && !document.hidden && !rail.pausedByUser
  if (canPlay) {
    autoScroll.play()
  } else {
    autoScroll.pause()
  }
}

function updateToggle(rail: Rail): void {
  const { toggle } = rail
  const label = rail.pausedByUser ? toggle.dataset.labelPlay : toggle.dataset.labelPause
  toggle.toggleAttribute('data-paused', rail.pausedByUser)
  toggle.setAttribute('aria-label', label ?? '')
}

// Toxunma ekranında hover yoxdur: barmaq zolağa dəyəndə düymə görünür, bir neçə saniyədən sonra gizlənir.
// Hər yeni toxunuş vaxtı yenidən başladır. Zolaq dayandırılıbsa, düymə CSS ilə onsuz da görünür.
function showToggleBriefly(rail: Rail): void {
  window.clearTimeout(rail.toggleTimer)
  rail.toggle.toggleAttribute('data-shown', true)
  rail.toggleTimer = window.setTimeout(function () {
    rail.toggle.removeAttribute('data-shown')
  }, TOGGLE_VISIBLE_AFTER_TOUCH_MS)
}

function startMoving(rail: Rail): void {
  // Atribut Splide-dan ƏVVƏL yazılır: o, slaydların enini (axan zolağın boşluğu ilə) qurulanda ölçür.
  rail.root.dataset.rail = 'motion'
  rail.toggle.hidden = false
  rail.slider = new Splide(rail.root, buildOptions(rail))
  // AutoScroll Splide-ın ayrıca əlavəsidir: mount()-a verilməsə, avtomatik axın olmur.
  rail.slider.mount({ AutoScroll })
  syncPlayback(rail)
}

function stopMoving(rail: Rail): void {
  if (rail.slider) {
    rail.slider.destroy(true) // nüsxələri, inline stilləri və Splide siniflərini silir
    rail.slider = null
  }
  rail.root.dataset.rail = 'static'
  rail.toggle.hidden = true
}

// Hər dəfə sıfırdan qurulur ki, nüsxə sayı yeni enə uyğun olsun (köhnə say geniş ekranda boşluq buraxardı).
function chooseLayout(rail: Rail): void {
  stopMoving(rail)
  if (shouldMove()) {
    startMoving(rail)
  }
}

// Bölmə ekrandan çıxanda və tab gizlənəndə axın dayanır, qayıdanda davam edir (istifadəçi dayandırmayıbsa).
function watchVisibility(rail: Rail): void {
  ScrollTrigger.create({
    trigger: rail.root,
    start: 'top bottom', // zolağın üstü ekranın altına çatanda
    end: 'bottom top', // zolağın altı ekranın üstündən çıxanda
    onToggle: function (self) {
      rail.inView = self.isActive
      syncPlayback(rail)
    },
  })
  document.addEventListener('visibilitychange', function () {
    syncPlayback(rail)
  })
}

function watchResize(rail: Rail): void {
  let timer = 0
  window.addEventListener('resize', function () {
    window.clearTimeout(timer)
    timer = window.setTimeout(function () {
      if (window.innerWidth === rail.lastWidth) {
        return
      }
      rail.lastWidth = window.innerWidth
      chooseLayout(rail)
    }, RESIZE_DELAY_MS)
  })
  // İstifadəçi sistemdə «hərəkəti azalt»-ı səhifə açıq ikən dəyişsə.
  window.matchMedia(REDUCED_MOTION_QUERY).addEventListener('change', function () {
    chooseLayout(rail)
  })
}

// ClientRouter işlənmir: skript səhifə başına bir dəfə işləyir, dinləyicilər səhifə ilə birlikdə gedir.
// Əlavə olunsa: `astro:page-load`-da çağırın, `astro:before-swap`-da slider.destroy() edin.
export async function initLogoRail(): Promise<void> {
  const root = document.getElementById(RAIL_ID)
  const toggle = root?.querySelector<HTMLButtonElement>('.cust-toggle')
  if (!root || !toggle) {
    return // CUSTOMERS.show false-dur: səhifədə sektor lenti var, zolaq yoxdur
  }

  const rail: Rail = {
    root,
    toggle,
    slider: null,
    pausedByUser: false,
    inView: false,
    pxPerFrame: 0,
    lastWidth: window.innerWidth,
    toggleTimer: 0,
  }

  // Loader ekrandaykən brauzer ən məşğul vaxtını keçirir: kadr ölçməsi orada yanlış çıxır (zolaq iki dəfə
  // sürətli axardı). Loader gedənə qədər Splide-sız sıra durur — o, axan zolağın ilk kadrı ilə eynidir.
  await whenLoaderGone()
  const frameMs = await measureFrameMs()
  rail.pxPerFrame = (SPEED_PX_PER_SECOND * frameMs) / 1000

  toggle.addEventListener('click', function () {
    rail.pausedByUser = !rail.pausedByUser
    updateToggle(rail)
    syncPlayback(rail)
  })
  // Siçan üçün deyil (onda CSS-dəki hover işləyir): barmaq və ya qələm zolağa dəyəndə.
  root.addEventListener(
    'pointerdown',
    function (event) {
      if (event.pointerType !== 'mouse') {
        showToggleBriefly(rail)
      }
    },
    { passive: true },
  )

  chooseLayout(rail)
  watchVisibility(rail)
  watchResize(rail)
}
