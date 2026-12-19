import { editor } from './editor.js'
const $ = (s) => document.querySelector(s)
const view = $('#view'),
  alert = $('#alert'),
  dialog = $('#dialog')
const channel = new BroadcastChannel('mb-session')
let session,
  csrf,
  dirty,
  generation = 0,
  lastRow,
  save,
  poll,
  lastActivity = -Infinity
const escape = (value) =>
  String(value ?? '').replace(
    /[&<>"']/g,
    (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c],
  )
const options = (items, selected) =>
  items.map((item) => `<option ${item === selected ? 'selected' : ''}>${escape(item)}</option>`).join('')
const time = (date) => (date ? new Date(date).toLocaleString(undefined, { timeZoneName: 'short' }) : '—')
function notice(text = '') {
  $('#notice').textContent = text
}
function clear() {
  alert.hidden = true
  alert.replaceChildren()
  notice()
}
function error(e) {
  if (e.name === 'AbortError') return
  notice()
  alert.hidden = false
  alert.textContent = e.message
  if (Array.isArray(e.details))
    for (const issue of e.details) {
      const button = document.createElement('button')
      button.textContent = issue.field + ' · ' + issue.message
      button.onclick = () => {
        const target = $('#' + issue.field)
        const control = target?.querySelector('input, select, textarea') || target || $('#body')
        control?.focus()
      }
      alert.append(' ', button)
    }
  if (e.status === 409 || e.status === 429 || !e.status || e.status >= 500) {
    const retry = document.createElement('button')
    retry.textContent = 'Reload saved state'
    retry.onclick = () => leave(start)
    alert.append(' ', retry)
  }
  alert.focus()
}
async function api(path, method = 'GET', body, background = false) {
  const epoch = generation
  const headers = { 'Content-Type': 'application/json', 'X-CSRF': csrf || '' }
  if (!background) headers['X-Activity'] = 'user'
  const res = await fetch(path, {
    method,
    headers,
    body: method === 'GET' ? undefined : JSON.stringify(body),
    cache: 'no-store',
    redirect: 'error',
  })
  const data = await res.json().catch(() => null)
  if (epoch !== generation) throw new DOMException('Changed page', 'AbortError')
  if (!res.ok) {
    if (session && data?.accessUnavailable && path !== '/auth/sign-out') {
      reset()
      session = null
      $('#account').replaceChildren()
    }
    if (session && (res.status === 401 || (res.status === 403 && data?.error === 'Account disabled'))) {
      await login(
        res.status === 401
          ? 'Your session expired. Sign in again. Unsaved edits were lost.'
          : 'This account cannot access MessageBridge.',
      )
      throw new DOMException('Ended', 'AbortError')
    }
    throw Object.assign(new Error(data?.error || 'Request failed. Try again.'), {
      status: res.status,
      details: data?.details,
    })
  }
  return data
}
function reset() {
  generation++
  $('#activity-notice').textContent = ''
  clearTimeout(poll)
  dirty = false
  save = null
  dialog.close()
  dialog.replaceChildren()
  clear()
  view.replaceChildren()
}
async function login(message = '') {
  reset()
  session = null
  $('#account').replaceChildren()
  const start = await api('/auth/start')
  csrf = start.csrf
  $('#account').innerHTML = `<span class="pill">${escape(start.environment)}</span>`
  view.innerHTML = `<form class="panel stack login">
    <span class="eye">Operator access</span><h1>Sign in to manage templates</h1>
    <label>Account<input required autocomplete="username" name="account"></label>
    <label>Password<input required autocomplete="current-password" type="password" name="password"></label>
    <button class="primary">Sign in</button></form>`
  if (message) notice(message)
  $('form').onsubmit = async (e) => {
    e.preventDefault()
    const button = $('form button')
    button.disabled = true
    try {
      await api('/auth/sign-in', 'POST', Object.fromEntries(new FormData(e.target)))
      channel.postMessage('changed')
      await startSession()
    } catch (err) {
      error(err)
    } finally {
      button.disabled = false
    }
  }
}
function ask(title, description, choices) {
  dialog.innerHTML = `<section class="stack"><h2 id="dialog-title">${escape(title)}</h2><p>${escape(description)}</p>
    <form method="dialog" class="actions">${choices.map((x, i) => `<button class="${i ? 'primary' : ''}" value="${i}">${escape(x)}</button>`).join('')}</form></section>`
  dialog.returnValue = '0'
  dialog.showModal()
  return new Promise((resolve) => {
    dialog.onclose = () => resolve(Number(dialog.returnValue))
  })
}
async function leave(next) {
  if (dirty) {
    const choice = await ask('Unsaved changes', 'Keep editing or save this version before leaving.', [
      'Stay',
      'Discard',
      'Save draft',
    ])
    if (!choice) return
    if (choice === 2) await save()
  }
  await next()
}
async function signOut(confirm = true) {
  if (
    confirm &&
    !(await ask('Sign out?', dirty ? 'Unsaved edits will be lost.' : 'End this dashboard session?', [
      'Stay',
      'Sign out',
    ]))
  )
    return
  try {
    await api('/auth/sign-out', 'POST', {})
    channel.postMessage('signed-out')
    history.replaceState(null, '', '/sign-in')
    await login('Signed out')
  } catch {
    reset()
    view.innerHTML = '<button id="again">Retry sign-out</button>'
    $('#again').onclick = () => signOut(false)
    notice('Sign-out could not be confirmed.')
  }
}
function url(values) {
  const query = new URLSearchParams(location.search)
  for (const [key, value] of Object.entries(values)) value ? query.set(key, value) : query.delete(key)
  history.replaceState(null, '', '/templates?' + query)
}
async function startSession() {
  reset()
  session = await api('/v1/session')
  lastActivity = -Infinity
  csrf = session.csrf
  $('#account').innerHTML =
    `<span class="pill">${escape(session.scope.split(':').filter(Boolean).join(' · '))}</span><span>${escape(session.login)}</span><button>Sign out</button>`
  $('#account button').onclick = () => signOut()
  const id = new URLSearchParams(location.search).get('revision')
  if (id && /^[0-9a-f-]{36}$/.test(id)) await open(id)
  else await list()
}
async function start() {
  try {
    await startSession()
  } catch (e) {
    if (e.status === 401) await login()
    else error(e)
  }
}
async function list() {
  reset()
  url({ revision: null })
  notice('Loading templates…')
  const query = new URLSearchParams(location.search)
  const data = await api('/v1/templates?' + query)
  const offset = Number(query.get('cursor')) || 0
  const filters = {
    application: data.apps,
    locale: session.locales,
    variant: ['Text', 'Image', 'Attachment', 'SecureLink'],
    status: [
      'Draft',
      'Submitting',
      'Pending',
      'Approved',
      'Rejected',
      'Paused',
      'Disabled',
      'Reclassified',
      'Incompatible',
      'Retired',
    ],
    publication: ['Published', 'Unpublished'],
  }
  const rows = data.rows
    .map(
      (r) => `<tr>
    <td><button class="link" data-id="${r.id}">${escape(r.name)}</button><br><small>${escape(r.key)}</small></td>
    <td data-label="Format">${escape(r.locale)} · ${escape(r.variant)}</td>
    <td data-label="Latest">v${r.number} <span class="pill ${r.state === 'Approved' ? 'good' : ''}">${escape(r.state)}</span></td>
    <td data-label="Active">${
      Object.entries(r.active)
        .map(([a, v]) => escape(a) + ' v' + v)
        .join(', ') || 'Unpublished'
    }</td>
    <td data-label="Sync"><small>${time(r.observed)}</small> ${r.stale ? '<span class="pill warn">Stale</span>' : ''}</td></tr>`,
    )
    .join('')
  clear()
  view.innerHTML = `<section class="stack"><div class="row"><div><span class="eye">WhatsApp · Utility</span><h1>Templates</h1></div>
    <div class="actions"><button id="import">Import from Meta</button><button id="new" class="primary">+ New utility template</button></div></div>
    <form class="panel stack"><div class="filters"><label>Search<input name="search" placeholder="Key or name" value="${escape(query.get('search'))}"></label>
    ${Object.entries(filters)
      .map(
        ([k, items]) =>
          `<label>${k[0].toUpperCase() + k.slice(1)}<select name="${k}"><option value="">All</option>${options(items, query.get(k))}</select></label>`,
      )
      .join('')}</div>
    <div class="actions"><button>Apply filters</button><button type="button" class="link" id="clear">Clear filters</button></div></form>
    <div class="panel">${
      rows
        ? `<table><thead><tr><th>Template</th><th>Locale & variant</th><th>Latest revision</th><th>Active by application</th><th>Last sync</th></tr></thead><tbody>${rows}</tbody></table>`
        : query.size
          ? 'No matching templates. Clear filters to see all.'
          : 'No templates yet. Create a utility template or import one from Meta.'
    }</div>
    <div class="row"><button id="prev" ${offset ? '' : 'disabled'}>Previous</button><small>Page ${Math.floor(offset / 25) + 1}</small><button id="next" ${data.more ? '' : 'disabled'}>Next</button></div></section>`
  $('form').onsubmit = (e) => {
    e.preventDefault()
    url({ ...Object.fromEntries(new FormData(e.target)), cursor: 0 })
    list()
  }
  $('#clear').onclick = () => {
    history.replaceState(null, '', '/templates')
    list()
  }
  $('#prev').onclick = () => {
    url({ cursor: offset - 25 })
    list()
  }
  $('#next').onclick = () => {
    url({ cursor: offset + 25 })
    list()
  }
  $('#new').onclick = () => open()
  $('#import').onclick = importTemplate
  for (const row of view.querySelectorAll('[data-id]')) {
    row.onclick = () => {
      lastRow = row.dataset.id
      open(lastRow)
    }
    if (row.dataset.id === lastRow) row.focus()
  }
}
async function importTemplate() {
  reset()
  view.innerHTML = `<section class="panel stack"><button class="link" id="back">← Templates</button><h1>Import from Meta</h1>
    <form class="stack"><label>Provider name<input required placeholder="sample_receipt"></label><button>Search inventory</button></form>
    <div class="stack" id="results"></div></section>`
  $('#back').onclick = list
  $('form').onsubmit = async (e) => {
    e.preventDefault()
    clear()
    const rows = await api('/v1/provider-templates?name=' + encodeURIComponent($('input').value))
    $('#results').innerHTML =
      rows
        .map(
          (r, i) =>
            `<div><button data-pick="${i}">Map ${escape(r.name)} · ${escape(r.language)}</button><pre>${escape(JSON.stringify(r.components, null, 2))}</pre></div>`,
        )
        .join('') || 'No matches'
    for (const b of view.querySelectorAll('[data-pick]')) b.onclick = () => open(null, rows[b.dataset.pick])
  }
}
async function open(id, provider, copy, background = false) {
  reset()
  url({ revision: id })
  notice('Loading editor…')
  const ctx = {
    session,
    view,
    api,
    escape,
    time,
    options,
    ask,
    leave,
    list,
    open,
    clear,
    notice,
    error,
    changed: (v) => {
      dirty = v
    },
    saver: (fn) => {
      save = fn
    },
    later: (fn, delay = 4500) => {
      poll = setTimeout(fn, delay)
    },
  }
  await editor(ctx, id, provider, copy, background)
}
async function verify() {
  if (!session) return
  try {
    const current = await api('/v1/session', 'GET', null, true)
    if (current.login !== session.login || current.expires !== session.expires) await start()
  } catch (e) {
    if (e.name !== 'AbortError') {
      reset()
      session = null
      $('#account').replaceChildren()
      error(e)
    }
  }
}
channel.onmessage = (e) => (e.data === 'signed-out' ? login('Signed out') : start())
window.addEventListener('unhandledrejection', (e) => {
  e.preventDefault()
  error(e.reason)
})
window.addEventListener('pagehide', () => {
  reset()
  $('#account').replaceChildren()
})
window.addEventListener('pageshow', (e) => {
  if (e.persisted) start()
})
window.addEventListener('beforeunload', (e) => {
  if (dirty) {
    e.preventDefault()
    e.returnValue = true
  }
})
// Only deliberate interaction extends idle time. Never post draft contents or keep an unattended tab alive.
async function activity(event) {
  if (!session || !event.isTrusted || document.hidden || performance.now() - lastActivity < 15000) return
  lastActivity = performance.now()
  const epoch = generation
  try {
    await api('/v1/session/activity', 'POST')
    $('#activity-notice').textContent = ''
  } catch (e) {
    if (e.name === 'AbortError') return
    if (!session) return error(e)
    if (epoch === generation)
      $('#activity-notice').textContent = 'Activity could not be confirmed. Save your draft before the session expires.'
  }
}
for (const name of ['input', 'keydown', 'pointerdown']) document.addEventListener(name, activity)
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) verify()
})
setInterval(verify, 30000)
start()
