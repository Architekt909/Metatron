// Adds "Dark (colour-blind safe)" to DocFX's theme menu. Choosing it selects DocFX's own dark theme and keeps a
// separate flag in localStorage, which main.css reads (through an attribute on <html>) to swap only the syntax colours.
// Any other choice in the menu clears the flag.
const paletteKey = 'mt-palette'
const colourBlindSafe = 'cb'

// A browser that blocks site data throws on any localStorage access. The page then keeps the default palette, and the
// error must not escape: DocFX awaits this module before it starts search and highlighting.
function readPalette () {
  try {
    return localStorage.getItem(paletteKey)
  } catch {
    return null
  }
}

function writePalette (value) {
  try {
    if (value === null) {
      localStorage.removeItem(paletteKey)
    } else {
      localStorage.setItem(paletteKey, value)
    }
  } catch {
    // Storage is blocked: the choice still applies to this page, and is simply not remembered.
  }
}

function applyPalette (value = readPalette()) {
  if (value === colourBlindSafe) {
    document.documentElement.setAttribute('data-mt-palette', colourBlindSafe)
  } else {
    document.documentElement.removeAttribute('data-mt-palette')
  }
}

function addPaletteChoice () {
  const darkIcon = document.querySelector('form.icons .dropdown-menu a.dropdown-item > i.bi-moon')
  if (!darkIcon) return
  const darkItem = darkIcon.parentElement
  const menu = darkItem.closest('.dropdown-menu')
  if (menu.querySelector('[data-mt-palette-choice]')) return

  const choice = document.createElement('a')
  choice.className = 'dropdown-item'
  choice.href = '#'
  choice.dataset.mtPaletteChoice = ''
  choice.innerHTML = "<i class='bi bi-eye'></i> Dark (colour-blind safe)"
  choice.addEventListener('click', event => {
    event.preventDefault()
    // The dark item's click runs DocFX's own theme switch, and the menu listener below clears the flag on the way.
    darkItem.click()
    writePalette(colourBlindSafe)
    applyPalette(colourBlindSafe)
  })

  const entry = document.createElement('li')
  entry.append(choice)
  darkItem.parentElement.after(entry)

  menu.addEventListener('click', event => {
    if (!event.target.closest('[data-mt-palette-choice]') && event.target.closest('a.dropdown-item')) {
      writePalette(null)
      applyPalette(null)
    }
  })
}

applyPalette()

export default {
  // The brand is dark first, so a first visit opens in dark mode; the reader's own pick in the theme menu still wins.
  defaultTheme: 'dark',
  start: () => {
    addPaletteChoice()
    new MutationObserver(addPaletteChoice).observe(document.body, { childList: true, subtree: true })
  }
}
