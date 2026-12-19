const $ = (s) => document.querySelector(s)
export function publication(ctx, r, impact, history) {
  const { session, escape: h, time, api, ask, open } = ctx
  const active = impact.rows
    .filter((x) => x.grant?.current === r.id || x.grant?.scheduled === r.id || x.waiting)
    .map((x) => x.applicationId)
  const eligible =
    !r.stop &&
    r.status === 'Approved' &&
    r.category === 'UTILITY' &&
    Date.now() - Date.parse(r.observed) < session.freshMinutes * 60000
  const title = `${r.key} · ${r.locale} · ${r.variant} · v${r.number}`
  function compare(row) {
    if (!row.previous) return 'No current revision'
    const keys = ['header', 'body', 'headerFields', 'bodyFields', 'buttons', 'footer', 'named']
    const diff = keys.filter((k) => JSON.stringify(row.previous[k]) !== JSON.stringify(r.draft[k]))
    return diff.length
      ? `<details><summary>Changes · ${diff.join(', ')}</summary>${diff
          .map(
            (k) =>
              `<strong>${k}</strong><pre>${h(JSON.stringify(row.previous[k]))}\n→ ${h(JSON.stringify(r.draft[k]))}</pre>`,
          )
          .join('')}</details>`
      : 'Same wording and schema'
  }
  $('#publication').innerHTML = `<div class="panel stack"><h2>Application access</h2>
    <div>${h(title)} · ${eligible ? 'Ready to publish' : 'Publication requires current utility approval.'}</div>
    <div>Requests for this revision · ${impact.usage.map((x) => h(x.applicationId) + ' ' + h(x.state) + ' ' + x.count).join(' · ') || 'None'}</div>
    <small>Observed ${time(impact.asOf)}. Publishing changes future intake. Pinned work may finish. Withdrawal blocks all waiting revisions of this variant for the selected product. Committed sends cannot be recalled.</small>
    ${impact.rows
      .map(
        (
          x,
          i,
        ) => `<fieldset class="stack"><label class="actions"><input type="checkbox" name="app" value="${i}" ${r.draft.proposed.includes(x.applicationId) ? 'checked' : ''}>
      ${h(x.applicationId)} · ${x.current ? 'v' + x.current : 'None'} → v${r.number} · ${x.waiting ?? 'Unknown'} waiting</label>
      <small>${h(x.grant?.scheduleStatus)} ${x.grant?.effective ? time(x.grant.effective) : ''}</small>
      ${compare(x)}<strong role="status" id="result${i}"></strong></fieldset>`,
      )
      .join('')}
    <div class="grid"><label>Reason · no customer data<input id="reason" maxlength="160"></label>
    <label>Publish at · local time, blank for now<input type="datetime-local" id="when"></label></div>
    <div class="actions"><button class="primary" id="publish" ${eligible ? '' : 'disabled'}>Publish selected</button>
    <button id="withdraw">Withdraw selected</button>
    ${!r.stop ? '<button class="danger" id="disable">Disable revision</button>' : ''}
    ${r.stop !== 'Retired' ? '<button class="danger" id="retire">Retire revision</button>' : ''}</div></div>
    <div class="panel stack"><h2>Change history</h2>
    ${
      history
        .map(
          (
            x,
          ) => `<p><strong>${h(x.action)}</strong> · ${h(x.actor)} · ${time(x.at)} · ${h(x.applicationId)} ${h(x.reason)}
      <br><small>${x.before || '—'} → ${x.after || '—'} · version ${x.version}</small></p>`,
        )
        .join('') || 'No changes recorded.'
    }</div>`
  for (const action of ['Publish', 'Withdraw', 'Disable', 'Retire']) {
    const button = $('#' + action.toLowerCase())
    if (!button) continue
    button.onclick = async () => {
      const reason = $('#reason').value.trim()
      if (!reason) {
        $('#reason').focus()
        ctx.notice('Provide a reason.')
        return
      }
      if ($('#save') && $('#issues').textContent.startsWith('Unsaved')) {
        ctx.notice('Save your edits first.')
        return
      }
      const stop = ['Disable', 'Retire'].includes(action)
      const selected = [...document.querySelectorAll('[name=app]:checked')]
      const apps = stop ? active : selected.map((x) => impact.rows[x.value].applicationId)
      if (!stop && !apps.length) {
        ctx.notice('Select at least one application.')
        return
      }
      const effective =
        action === 'Publish' && $('#when').value ? new Date($('#when').value).toISOString() : null
      const scope = stop
        ? 'All pinned work and active applications including ' + (apps.join(', ') || 'none')
        : apps.join(', ')
      if (
        !(await ask(
          action + '?',
          title + ' · ' + scope + ' · ' + (effective ? time(effective) : 'Immediately') + ' · ' + reason,
          ['Cancel', action],
        ))
      )
        return
      button.disabled = true
      if (stop)
        await api('/v1/template-revisions/' + r.id + '/' + action.toLowerCase(), 'POST', {
          version: r.version,
          reason,
        })
      else
        for (const box of selected) {
          const row = impact.rows[box.value],
            result = $('#result' + box.value)
          try {
            const change = {
              revision: r.id,
              variant: r.variant,
              version: row.grant?.version || 0,
              action,
              reason,
              effective,
            }
            row.grant = await api(
              '/v1/applications/' + row.applicationId + '/template-grants/' + r.key + '/' + r.locale,
              'PUT',
              change,
            )
            box.checked = false
            result.textContent = 'Saved'
          } catch (e) {
            result.textContent = e.message
            ctx.error(e)
          }
        }
      if (stop || !selected.some((x) => x.checked)) {
        await open(r.id)
        ctx.notice('Access changes saved.')
      } else button.disabled = false
    }
  }
}
