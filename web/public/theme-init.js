try {
  var t = localStorage.getItem('meshstead.theme')
  document.documentElement.dataset.theme = t === 'dusk' ? 'dusk' : 'garden'
  var m = localStorage.getItem('meshstead.colorMode')
  var dark = m === 'dark' || (m !== 'light' && window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches)
  document.documentElement.dataset.colorMode = dark ? 'dark' : 'light'
} catch (e) {}
