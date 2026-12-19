import { publication } from './publication.js'
const $ = (s) => document.querySelector(s)
const tokens = (text) => [...new Set([...text.matchAll(/\{\{([a-z0-9_]+)\}\}/g)].map((m) => m[1]))]
const blank = (locale) => ({
  key: '',
  name: '',
  purpose: '',
  locale,
  variant: 'Text',
  header: '',
  body: '',
  footer: '',
  named: true,
  headerFields: [],
  bodyFields: [],
  buttons: [],
  proposed: [],
})
function fromInventory(record) {
  const d = blank(record.language.replace('_', '-'))
  d.name = record.name
  d.named = record.format === 'NAMED'
  for (const c of record.components) {
    if (c.type === 'HEADER') {
      d.header = c.text || ''
      d.variant = { DOCUMENT: 'Attachment', IMAGE: 'Image' }[c.format] || 'Text'
    }
    if (c.type === 'BODY') d.body = c.text
    if (c.type === 'FOOTER') d.footer = c.text
    if (c.type === 'BUTTONS')
      d.buttons = c.buttons.map((b, index) => ({
        index,
        type: b.type,
        label: b.text,
        prefix: (b.url || '').replace(/\{\{1\}\}$/, ''),
        example: '',
        limit: 128,
      }))
  }
  return d
}
export async function editor(ctx, id, provider, copy, background) {
  const { view, session, escape: h, options, api, open, clear, notice, changed, ask, leave, list } = ctx
  const base = '/v1/template-revisions/' + id
  const [data, revisions, impact, history] = id ? await load(api, base, background) : []
  const r = data?.revision
  const d = structuredClone(
    r?.draft || copy || (provider ? fromInventory(provider) : blank(session.locales[0])),
  )
  const locked = r && (r.status !== 'Draft' || r.stop)
  const apps = impact?.rows.map((x) => x.applicationId) || (await api('/v1/templates')).apps
  const title = r
    ? `${d.key} · ${d.locale} · ${d.variant} · v${r.number}`
    : copy
      ? 'New revision or locale'
      : provider
        ? 'Map existing template'
        : 'New utility template'
  const input = (key, label, max) =>
    `<label>${label}<input id="${key}" maxlength="${max}" value="${h(d[key])}"></label>`
  const pick = (key, label, values) =>
    `<label>${label}<select id="${key}">${options(values, d[key])}</select></label>`
  clear()
  view.innerHTML = `<div class="stack"><div class="row"><button id="back" class="link">← Templates</button>
    ${r ? `<label>Revision<select id="revision">${revisions.map((x) => `<option value="${x.id}" ${id === x.id ? 'selected' : ''}>${h(x.locale)} · ${h(x.variant)} · v${x.number} · ${h(x.stop || x.status)}</option>`).join('')}</select></label>` : ''}</div>
    <h1>${h(title)}</h1><div id="review" class="stack"></div>
    <div class="split"><form id="edit" class="panel stack">
    <div class="row"><h2>Template details</h2><button type="button" id="jump" class="link">Jump to preview ↓</button></div>
    <fieldset id="fields" class="stack" ${locked ? 'disabled' : ''}>
    <div class="grid">${input('key', 'Logical key', 64)}${input('name', 'Friendly name', 100)}</div>
    ${input('purpose', 'Transaction purpose and merchant', 240)}
    <div class="grid">${pick('locale', 'Locale', session.locales)}${pick('variant', 'Variant', ['Text', 'Attachment', 'Image', 'SecureLink'])}</div>
    <small id="mapping"></small>
    <label>Variables<select id="style">${options(['Named', 'Numbered'], d.named ? 'Named' : 'Numbered')}</select></label>
    <div id="sampleBox" class="stack"><label>Synthetic sample<input type="file" id="sample" accept="application/pdf,image/png,image/jpeg"></label>
    <small>${h(r?.sampleType || 'PDF up to 10 MiB or PNG / JPEG up to 5 MiB, subject to the configured limit.')}</small></div>
    <section id="textHeader" class="stack">${input('header', 'Header · optional, 60 characters', 60)}
    <div id="headerFields" class="stack"></div></section>
    <label>Body · up to 1,024 characters<textarea maxlength="1024" id="body" placeholder="Sankrav · {{merchant}} received {{amount}}.">${h(d.body)}</textarea></label>
    <div class="actions"><button type="button" id="insert">+ Insert variable</button><small>Use {{merchant}} or {{1}} in display order.</small></div>
    <div id="bodyFields" class="stack"></div>
    ${input('footer', 'Footer · optional', 60)}<small id="remaining"></small>
    <h3>Buttons</h3><div id="buttons" class="stack"></div><button type="button" id="add">+ Add button</button>
    <h3>Proposed applications</h3><small>Selections here do not grant access.</small>
    <div class="actions">${apps.map((a) => `<label class="actions"><input type="checkbox" name="proposed" value="${h(a)}" ${d.proposed.includes(a) ? 'checked' : ''}>${h(a)}</label>`).join('')}</div>
    </fieldset>
    ${
      locked
        ? ''
        : `<div class="actions"><button type="submit" class="primary" id="save">${provider ? 'Import mapping' : 'Save draft'}</button>
    <button type="button" id="validate">Validate</button></div>`
    }
    </form>
    <aside class="stack" tabindex="-1" id="preview"><div class="row"><h2>Phone preview</h2><span class="pill">Simulation</span></div>
      <div class="phone"><h3>Sankrav Notifications</h3><div class="bubble"></div></div>
      <small>Only synthetic examples appear here. Buttons are inactive.</small>
      <button class="link" id="return">↑ Back to form</button><div id="issues" role="status"></div>
    </aside></div>
    <div id="publication" class="stack"></div></div>`
  $('#back').onclick = () => leave(list)
  $('#jump').onclick = () => $('#preview').focus()
  $('#return').onclick = () => $('#jump').focus()
  if (r || copy) $('#key').disabled = true
  if (r) {
    $('#locale').disabled = true
    $('#variant').disabled = true
  }
  bindEditor(ctx, d, provider, r)
  if (r) {
    $('#revision').onchange = async (e) => {
      const value = e.target.value
      e.target.value = id
      await leave(() => open(value))
    }
    $('#issues').textContent = data.issues.map((x) => x.message).join(' ')
    review(ctx, data, impact, title)
    publication(ctx, r, impact, history)
  }
  async function save() {
    clear()
    const edit = { draft: d, version: r?.version || 0 }
    const file = $('#sample').files[0]
    if (file && !provider) {
      if (file.size > Math.min(session.maxBytes, (d.variant === 'Image' ? 5 : 10) * 1048576))
        throw Error('Sample exceeds the allowed size.')
      edit.mime = file.type
      edit.sample = await new Promise((resolve, reject) => {
        const reader = new FileReader()
        reader.onload = () => resolve(reader.result.split(',')[1])
        reader.onerror = () => reject(Error('Cannot read sample'))
        reader.readAsDataURL(file)
      })
    }
    const path = r ? base : copy ? '/v1/templates/' + copy.key + '/revisions' : '/v1/templates'
    try {
      const saved = provider
        ? await api('/v1/template-imports', 'POST', { name: provider.name, id: provider.id, draft: d })
        : await api(path, r ? 'PUT' : 'POST', edit)
      changed(false)
      return saved.id
    } catch (e) {
      if (e.status === 409) {
        const other = typeof e.details === 'string' ? e.details : r?.id
        if (other) {
          const current = await api('/v1/template-revisions/' + other)
          const panel = document.createElement('details')
          panel.open = true
          panel.innerHTML = `<summary>Compare saved version and proposed edits</summary><pre>${h(JSON.stringify(current.revision.draft, null, 2))}</pre>
            <pre>${h(JSON.stringify(d, null, 2))}</pre><button>Discard edits and open saved version</button>`
          panel.querySelector('button').onclick = () => open(other)
          view.prepend(panel)
        }
      }
      throw e
    }
  }
  ctx.saver(save)
  $('#edit').onsubmit = async (e) => {
    e.preventDefault()
    if (locked) return
    const button = $('#save')
    button.disabled = true
    try {
      await open(await save())
      notice(provider ? 'Mapping imported. Check eligibility.' : 'Draft saved. No submission was made.')
    } finally {
      button.disabled = false
    }
  }
  if (!locked)
    $('#validate').onclick = async () => {
      clear()
      const result = await api('/v1/template-preview', 'POST', d)
      const savedSample = r?.sampleType && !$('#sample').files.length
      const issues = result.issues.filter((issue) => issue.field !== 'sample' || !savedSample)
      if (issues.length) {
        ctx.error(Object.assign(new Error('Check these fields before submission.'), { details: issues }))
        return
      }
      $('#issues').textContent = 'Template wording and fields are valid.'
      $('#preview').focus()
    }
}
async function load(api, base, background) {
  const read = (path) => api(path, 'GET', null, background)
  const data = await read(base)
  return [
    data,
    ...(await Promise.all([
      read('/v1/templates/' + data.revision.key + '/revisions'),
      read(base + '/impact'),
      read(base + '/history'),
    ])),
  ]
}
function bindEditor(ctx, d, provider, r) {
  const { escape: h, options, changed } = ctx
  function fields(part) {
    const key = part + 'Fields'
    const names = tokens(d[part])
    if (
      d[key].length === names.length &&
      $('#' + key).children.length === names.length &&
      names.every((n, i) => n === d[key][i]?.name)
    )
      return
    d[key] = names.map(
      (name) => d[key].find((x) => x.name === name) || { name, type: 'Text', limit: 64, example: '' },
    )
    $('#' + key).innerHTML = d[key]
      .map(
        (f, i) => `<div class="fields" data-var="${key}" data-i="${i}">
      <label>${h(f.name)} · type<select name="type">${options(['Text', 'Amount', 'Date', 'Reference'], f.type)}</select></label>
      <label>Limit<input type="number" min="1" max="1024" name="limit" value="${f.limit}"></label>
      <label>Example<input name="example" value="${h(f.example)}"></label></div>`,
      )
      .join('')
  }
  function buttons() {
    $('#buttons').innerHTML = d.buttons
      .map(
        (b, i) => `<fieldset class="stack" data-var="buttons" data-i="${i}"><legend>Index ${i}</legend>
      <div class="grid"><label>Type<select name="type">${options(['URL', 'QUICK_REPLY'], b.type)}</select></label>
      <label>Label<input name="label" maxlength="25" value="${h(b.label)}"></label></div>
      <label>Approved HTTPS prefix · URL only<input name="prefix" value="${h(b.prefix)}"></label>
      <div class="grid"><label>Example suffix or payload<input name="example" value="${h(b.example)}"></label>
      <label>Limit<input name="limit" type="number" max="256" min="1" value="${b.limit}"></label></div>
      <button type="button" data-remove="${i}">Remove</button></fieldset>`,
      )
      .join('')
    for (const b of document.querySelectorAll('[data-remove]'))
      b.onclick = () => {
        d.buttons.splice(Number(b.dataset.remove), 1)
        d.buttons.forEach((item, i) => {
          item.index = i
        })
        buttons()
        render(true)
      }
  }
  function render(dirty = false) {
    if (dirty) {
      changed(true)
      if ($('#submit')) $('#submit').disabled = true
      $('#issues').textContent = 'Unsaved changes. Save before submission.'
    }
    fields('header')
    fields('body')
    const media = ['Attachment', 'Image'].includes(d.variant)
    $('#sampleBox').hidden = !media || !!provider
    $('#textHeader').hidden = media
    $('#mapping').textContent = 'Provider locale · ' + d.locale.replace('-', '_') + ' · ' + d.variant
    $('#remaining').textContent = 60 - d.footer.length + ' footer characters remaining'
    const preview = (key) =>
      h(
        d[key].replace(
          /\{\{([a-z0-9_]+)\}\}/g,
          (_, name) => d[key + 'Fields'].find((f) => f.name === name)?.example || '⟨' + name + '⟩',
        ),
      )
    $('.bubble').innerHTML =
      `<strong>${media ? h($('#sample').files[0]?.name || r?.sampleType || d.variant) : preview('header')}</strong>${preview('body') || 'Your message will appear here.'}<small>${h(d.footer)}</small>${d.buttons.map((b) => '<div>' + h(b.label || b.type) + '</div>').join('')}`
  }
  $('#edit').oninput = (e) => {
    const field = e.target,
      row = field.closest('[data-var]')
    if (row)
      d[row.dataset.var][row.dataset.i][field.name] =
        field.type === 'number' ? Number(field.value) : field.value
    else if (field.name === 'proposed')
      d.proposed = [...document.querySelectorAll('[name=proposed]:checked')].map((x) => x.value)
    else if (field.id === 'style') d.named = field.value === 'Named'
    else if (field.id in d) d[field.id] = field.value
    if (field.id === 'variant') {
      $('#sample').value = ''
      if (['Attachment', 'Image'].includes(d.variant)) {
        d.header = ''
        $('#header').value = ''
      }
    }
    render(true)
  }
  $('#insert').onclick = () => {
    const body = $('#body'),
      n = d.bodyFields.length + 1
    body.setRangeText(
      '{{' + (d.named ? 'value_' : '') + n + '}}',
      body.selectionStart,
      body.selectionEnd,
      'end',
    )
    body.dispatchEvent(new Event('input', { bubbles: true }))
    body.focus()
  }
  $('#add').onclick = () => {
    d.buttons.push({ index: d.buttons.length, type: 'URL', label: '', prefix: '', example: '', limit: 128 })
    buttons()
    render(true)
  }
  buttons()
  render()
}
function review(ctx, data, impact, title) {
  const { escape: h, session, open, ask, leave, api, time, later } = ctx
  const { revision: r, operation: op } = data
  const stale = r.observed && Date.now() - Date.parse(r.observed) > session.freshMinutes * 60000
  const busy = op && ['Queued', 'Running', 'RateLimited', 'Uncertain'].includes(op.state)
  const draft = r.status === 'Draft'
  const rejected = r.status === 'Rejected'
  const refresh = r.nextSync || (busy && op.due)
  const rateLimited = op?.state === 'RateLimited'
  const nextAction = rateLimited ? 'Next retry' : 'Next refresh'
  $('#review').innerHTML = `<div class="panel stack">
    <div class="row"><div><span class="pill ${stale || rejected ? 'warn' : 'good'}">${h(r.stop || r.status)} ${stale ? '· Stale' : ''}</span>
    ${h(r.category)} · ${h(r.reason)} <small>Last sync ${time(r.observed)}</small></div>
    <small>${h(r.providerName)} · edit ${r.version}</small></div>
    ${op ? `<small>${h(op.kind)} · ${rateLimited ? 'Rate limited' : h(op.state)} · ${op.id} · ${time(op.created)}
      ${op.error !== r.reason ? h(op.error) : ''} ${refresh ? nextAction + ' ' + time(refresh) : ''}</small>` : ''}
    <div class="actions"><button id="copy">${rejected ? 'Create corrected revision' : 'New revision or locale'}</button>
    ${
      r.stop
        ? ''
        : rejected && !r.providerId
          ? ''
          : draft
            ? `<button class="primary" id="submit" ${data.issues.length ? 'disabled' : ''}>Submit for review</button>`
            : `<button id="sync" ${busy || Date.parse(r.nextSync) > Date.now() ? 'disabled' : ''}>Refresh status</button>`
    }
    </div></div>`
  $('#copy').onclick = () => leave(() => open(null, null, r.draft))
  for (const action of ['submit', 'sync']) {
    const button = $('#' + action)
    if (!button) continue
    button.onclick = async () => {
      const target = session.simulation ? 'local simulation' : 'Meta test account'
      if (
        action === 'submit' &&
        !(await ask(
          'Submit for review?',
          title +
            ' · ' +
            r.providerName +
            ' · ' +
            target +
            ' · ' +
            (r.sampleType || 'No media') +
            ' · ' +
            [...r.draft.headerFields, ...r.draft.bodyFields]
              .map((f) => f.name + ' = ' + f.example)
              .join(', ') +
            '. This freezes the saved version and its synthetic examples.',
          ['Cancel', 'Submit'],
        ))
      )
        return
      button.disabled = true
      await api('/v1/template-revisions/' + r.id + '/' + action, 'POST', { version: r.version })
      await open(r.id)
    }
  }
  if (busy && op.state !== 'Uncertain' && !r.stop) {
    const delay = rateLimited ? Math.max(4500, Math.min(3600000, Date.parse(op.due) - Date.now())) : 4500
    later(async () => {
      const status = await api('/v1/template-operations/' + op.id, 'GET', null, true)
      const refreshRevision = () => open(r.id, null, null, true)
      if (status.state === 'Running' || status.state === 'Queued') later(refreshRevision)
      else await refreshRevision()
    }, delay)
  }
  if ($('#sync') && !busy && Date.parse(r.nextSync) > Date.now())
    setTimeout(
      () => {
        if ($('#sync') && location.search.includes(r.id)) $('#sync').disabled = false
      },
      Date.parse(r.nextSync) - Date.now() + 200,
    )
}
