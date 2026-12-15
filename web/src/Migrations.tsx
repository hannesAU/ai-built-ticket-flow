import { useEffect, useRef, useState } from 'react'
import { api, DbEnvironmentView, EfContextInfo, MigrationRepoInfo, MigrationRun } from './api'
import { useApp } from './store'
import { Empty, Icon } from './ui'

type Busy = 'pending' | 'script' | 'apply'

const REPO_KEY = 'ticketflow.migrations.repo'
const PICK_KEY = 'ticketflow.migrations.pick' // repo → { context, env }

function load<T>(key: string, fallback: T): T {
  try { const v = localStorage.getItem(key); return v === null ? fallback : JSON.parse(v) } catch { return fallback }
}
function save(key: string, value: unknown) {
  try { localStorage.setItem(key, JSON.stringify(value)) } catch { /* storage unavailable */ }
}

/** "Password=secret;" → "Password=••••••;" (also Pwd=, quoted values). */
export function maskPassword(cs: string): string {
  return cs.replace(/(^|;)(\s*(?:password|pwd)\s*=\s*)("[^"]*"|'[^']*'|[^;]*)/gi, (_m, sep, key) => `${sep}${key}••••••`)
}

/** 20261124021631_AddOrgRegion → 2026-11-24 02:16 */
function migrationDate(id: string): string {
  const m = /^(\d{4})(\d{2})(\d{2})(\d{2})(\d{2})/.exec(id)
  return m ? `${m[1]}-${m[2]}-${m[3]} ${m[4]}:${m[5]}` : ''
}

const defaultProtected = (env: string) => /prod/i.test(env)

/**
 * Migrations: shows and applies a DbContext's pending EF Core migrations against an environment, using the code as it is in
 * the working copy. Nothing runs until a button is pressed (no polling). Environments and their connection strings are
 * captured on first use, per repo and per DbContext.
 */
export function MigrationsView() {
  const app = useApp()
  const repos = app.state?.repos ?? []
  const [repo, setRepo] = useState<string>(() => load(REPO_KEY, ''))
  const [info, setInfo] = useState<MigrationRepoInfo | null>(null)
  const [loading, setLoading] = useState(false)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [context, setContext] = useState('')
  const [env, setEnv] = useState('')
  const [busy, setBusy] = useState<Busy | null>(null)
  const [startedAt, setStartedAt] = useState(0)
  const [result, setResult] = useState<MigrationRun | null>(null)
  const [confirming, setConfirming] = useState(false)
  const abort = useRef<AbortController | null>(null)
  const [, tick] = useState(0)

  // what happened while the page was away (an apply runs on even if the page is closed)
  useEffect(() => {
    api.migrationState().then(s => {
      if (s.lastApply) {
        setRepo(s.lastApply.repo)
        setResult(s.lastApply)
        save(PICK_KEY, { ...load(PICK_KEY, {}), [s.lastApply.repo]: { context: s.lastApply.context, env: s.lastApply.environment } })
      }
      if (s.running) app.toast({ title: 'A migrations action is still running', body: `${s.running.action} for ${s.running.repo} (${s.running.environment}) since ${new Date(s.running.startedAt).toLocaleTimeString()}`, tone: 'info' })
    }).catch(() => { /* shown on use */ })
  }, []) // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => save(REPO_KEY, repo), [repo])
  useEffect(() => {
    if (!busy) return
    const t = window.setInterval(() => tick(x => x + 1), 1000)
    return () => window.clearInterval(t)
  }, [busy])

  const loadRepo = async (name: string) => {
    setInfo(null)
    setLoadError(null)
    if (!name) return
    setLoading(true)
    try {
      const i = await api.migrationRepo(name)
      setInfo(i)
      const pick = load<Record<string, { context?: string; env?: string }>>(PICK_KEY, {})[name] ?? {}
      const ctx = i.detection.contexts.find(c => c.id === pick.context) ?? i.detection.contexts[0]
      setContext(ctx?.id ?? '')
      setEnv(i.environments.find(e => e.name === pick.env)?.name ?? i.environments[0]?.name ?? '')
    } catch (e) {
      setLoadError((e as Error).message)
    } finally {
      setLoading(false)
    }
  }
  useEffect(() => { loadRepo(repo) }, [repo]) // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => {
    if (repo && (context || env)) save(PICK_KEY, { ...load(PICK_KEY, {}), [repo]: { context, env } })
  }, [repo, context, env])

  const ctx = info?.detection.contexts.find(c => c.id === context)
  const environment = info?.environments.find(e => e.name === env)
  const target = environment?.targets[context]
  const hasConnection = !!target && !target.error
  const otherOp = app.state?.runningOp && app.state.runningOp.kind !== 'migrations' ? app.state.runningOp : undefined
  const blocked = otherOp ? `Waiting for "${otherOp.title}" to finish` : undefined
  const current = result && result.repo === repo && result.context === context && result.environment === env ? result : null
  const canApply = !!current && current.ok && current.action !== 'apply' && current.pending.length > 0

  const select = (c: string, e: string) => {
    setContext(c)
    setEnv(e)
    setResult(r => (r && r.repo === repo && r.context === c && r.environment === e ? r : null))
  }

  const run = async (kind: 'pending' | 'script') => {
    const ctl = new AbortController()
    abort.current = ctl
    setBusy(kind)
    setStartedAt(Date.now())
    try {
      setResult(await (kind === 'pending' ? api.migrationPending : api.migrationScript)(repo, context, env, ctl.signal))
    } catch (e) {
      if (!ctl.signal.aborted) app.toast({ title: kind === 'pending' ? 'Could not list migrations' : 'Could not generate the SQL', body: (e as Error).message, tone: 'bad' })
    } finally {
      if (abort.current === ctl) abort.current = null
      setBusy(null)
    }
  }

  const apply = async () => {
    if (!current) return
    setConfirming(false)
    setBusy('apply')
    setStartedAt(Date.now())
    try {
      const r = await api.migrationApply(repo, context, env, current.pending[current.pending.length - 1], current.pending)
      setResult(r)
      app.toast(r.ok
        ? { title: `Applied ${r.applied.length} migration${r.applied.length === 1 ? '' : 's'}`, body: `${ctx?.name} · ${env}`, tone: 'ok' }
        : { title: 'Migrations not applied', body: r.error ?? '', tone: 'bad' })
    } catch (e) {
      app.toast({ title: 'Could not apply migrations', body: (e as Error).message, tone: 'bad' })
    } finally {
      setBusy(null)
    }
  }

  const secs = busy ? Math.max(0, Math.round((Date.now() - startedAt) / 1000)) : 0
  const disabled = busy !== null

  return (
    <div className="page migrations">
      <div className="page-head">
        <h1>Migrations</h1>
      </div>
      <p className="muted lead">
        Pending EF Core migrations of a repo's DbContext, from the code in your working copy as it is now. Nothing runs until you press a
        button, and nothing is changed in git or on GitHub. <span className="mono">dotnet ef</span> builds the startup project, so other
        actions wait while it runs.
      </p>

      {repos.length === 0 ? (
        <Empty icon="database" title="No repositories configured">
          Add your repos under Settings → Repositories.
        </Empty>
      ) : (
        <section className="card">
          <div className="mig-grid">
            <span className="label">Repository</span>
            <div className="row-gap wrap">
              <select value={repo} disabled={disabled} onChange={e => { setRepo(e.target.value); setResult(null) }}>
                <option value="">Choose a repository…</option>
                {repos.map(r => <option key={r.name} value={r.name}>{r.name}</option>)}
              </select>
              {repo && <button className="btn small ghost" disabled={disabled || loading} onClick={() => loadRepo(repo)} title="Look for DbContexts again">
                <Icon name="refresh" size={13} /> Detect again</button>}
              {loading && <span className="spinner small" />}
            </div>

            {loadError && <><span /><div className="callout bad small">{loadError}</div></>}
            {info && info.detection.contexts.length === 0 && (
              <><span /><div className="callout info small">{info.detection.notes.join(' ') || 'No EF Core migrations found in this repo.'}</div></>
            )}

            {info && info.detection.contexts.length > 0 && (
              <>
                <span className="label">DbContext</span>
                <div className="mig-contexts">
                  {info.detection.contexts.map(c => (
                    <label key={c.id} className="check" title={c.id}>
                      {info.detection.contexts.length > 1 &&
                        <input type="radio" name="mig-context" checked={c.id === context} disabled={disabled} onChange={() => select(c.id, env)} />}
                      <strong>{c.name}</strong>
                      <span className="muted small">{c.migrationsProject.split('/')[0]} · {c.migrations} migration{c.migrations === 1 ? '' : 's'}</span>
                    </label>
                  ))}
                  {ctx && <Detected repo={repo} ctx={ctx} disabled={disabled} onChanged={d => setInfo(i => (i ? { ...i, detection: d } : i))} />}
                </div>

                <span className="label">Environment</span>
                <Environments repo={repo} context={context} envs={info.environments} value={env} disabled={disabled}
                  onSelect={e => select(context, e)}
                  onChanged={(envs, picked) => {
                    setInfo(i => (i ? { ...i, environments: envs } : i))
                    if (picked !== undefined) select(context, picked)
                  }} />

                {env && environment && ctx && (
                  <>
                    <span className="label">Connection</span>
                    <Connection key={`${repo}|${env}|${context}`} repo={repo} env={env} ctx={ctx} environment={environment} disabled={disabled}
                      onSaved={envs => { setInfo(i => (i ? { ...i, environments: envs } : i)); setResult(null) }} />
                  </>
                )}
              </>
            )}
          </div>

          {ctx && env && (
            <div className="release-actions">
              <span className="muted small">{blocked ?? (hasConnection ? `${target!.database} on ${target!.server}` : 'Save a connection string first')}</span>
              <span className="grow" />
              <button className="btn primary" disabled={disabled || !hasConnection || !!blocked} onClick={() => run('pending')}>
                {busy === 'pending' ? <span className="spinner small" /> : <Icon name="search" size={14} />} View pending migrations
              </button>
            </div>
          )}
          {busy && (
            <div className="release-busy muted small">
              <span className="spinner small" />
              {busy === 'apply' ? 'Applying migrations — this finishes even if you leave the page' : busy === 'script' ? 'Building and generating the SQL' : 'Connecting, building and listing migrations'}
              {' '}· {Math.floor(secs / 60)}:{String(secs % 60).padStart(2, '0')}
              {busy !== 'apply' && (
                <button className="btn small ghost danger" onClick={() => abort.current?.abort()}><Icon name="stop" size={13} /> Cancel</button>
              )}
            </div>
          )}
        </section>
      )}

      {current && (
        <ResultCard run={current} ctxName={ctx?.name ?? current.context} disabled={disabled || !!blocked} canApply={canApply}
          onScript={() => run('script')} onApply={() => setConfirming(true)} onRefresh={() => run('pending')} />
      )}

      {confirming && current && (
        <ApplyDialog run={current} ctxName={ctx?.name ?? current.context} isProtected={!!environment?.protected}
          onCancel={() => setConfirming(false)} onApply={apply} />
      )}
    </div>
  )
}

/** How dotnet ef is pointed at the context, and a way to override the startup project. */
function Detected({ repo, ctx, disabled, onChanged }: {
  repo: string; ctx: EfContextInfo; disabled: boolean; onChanged(d: MigrationRepoInfo['detection']): void
}) {
  const app = useApp()
  const [open, setOpen] = useState(false)
  const [startup, setStartup] = useState(ctx.startupProject)
  useEffect(() => setStartup(ctx.startupProject), [ctx.startupProject])

  const saveStartup = async (project?: string) => {
    try { onChanged(await api.setMigrationStartup(repo, ctx.id, project)) }
    catch (e) { app.toast({ title: 'Could not change the startup project', body: (e as Error).message, tone: 'bad' }) }
  }

  return (
    <div className="mig-detected">
      <button className="btn small ghost" onClick={() => setOpen(o => !o)}>
        <Icon name={open ? 'down' : 'chevron'} size={12} /> Detected as…
      </button>
      {ctx.notes.length > 0 && <span className="muted small tone-warn">{ctx.notes.join(' · ')}</span>}
      {open && (
        <dl className="mig-dl">
          <dt>--context</dt><dd className="mono">{ctx.id}</dd>
          <dt>--project</dt><dd className="mono">{ctx.migrationsProject}</dd>
          <dt>--startup-project</dt>
          <dd>
            <div className="row-gap wrap">
              <input className="mono small-input mig-wide" value={startup} disabled={disabled} onChange={e => setStartup(e.target.value)} />
              {startup !== ctx.startupProject && <button className="btn small" disabled={disabled} onClick={() => saveStartup(startup)}>Use this</button>}
              {ctx.startupOverridden && <button className="btn small ghost" disabled={disabled} onClick={() => saveStartup(undefined)}>Use detected</button>}
            </div>
            <div className="muted small">{ctx.startupRule}</div>
          </dd>
          {ctx.contextProject && <><dt>Declared in</dt><dd className="mono">{ctx.contextProject}</dd></>}
          {ctx.environmentVariables.length > 0 && (
            <><dt>Environment</dt><dd><span className="mono">{ctx.environmentVariables.join(', ')}</span>
              <div className="muted small">read by the design-time factory; each is set to the connection string for dotnet ef only</div></dd></>
          )}
        </dl>
      )}
    </div>
  )
}

/** Environment picker; "+ Add" names a new one (it's created when its first connection string is saved). */
function Environments({ repo, context, envs, value, disabled, onSelect, onChanged }: {
  repo: string; context: string; envs: DbEnvironmentView[]; value: string; disabled: boolean
  onSelect(env: string): void; onChanged(envs: DbEnvironmentView[], picked?: string): void
}) {
  const app = useApp()
  const [adding, setAdding] = useState(envs.length === 0)
  const [name, setName] = useState('')
  const [conn, setConn] = useState('')
  const [prot, setProt] = useState(false)
  const [saving, setSaving] = useState(false)
  const current = envs.find(e => e.name === value)
  useEffect(() => { if (envs.length === 0) setAdding(true) }, [envs.length])

  const add = async () => {
    const n = name.trim()
    if (envs.some(e => e.name.toLowerCase() === n.toLowerCase())) {
      app.toast({ title: `${n} already exists`, body: 'Pick it from the list to set its connection string.', tone: 'bad' })
      return
    }
    setSaving(true)
    try {
      const list = await api.saveMigrationConnection(repo, n, context, conn, prot)
      onChanged(list, list.find(e => e.name.toLowerCase() === n.toLowerCase())?.name ?? n)
      setAdding(false)
      setName('')
      setConn('')
    } catch (e) {
      app.toast({ title: 'Could not save the environment', body: (e as Error).message, tone: 'bad' })
    } finally {
      setSaving(false)
    }
  }

  const setProtected = async (p: boolean) => {
    try { onChanged(await api.setMigrationEnv(repo, value, p)) }
    catch (e) { app.toast({ title: 'Could not change the environment', body: (e as Error).message, tone: 'bad' }) }
  }

  const remove = async () => {
    if (!window.confirm(`Forget environment ${value} and all of its connection strings for this repo?`)) return
    try {
      const list = await api.setMigrationEnv(repo, value, false, true)
      onChanged(list, list[0]?.name ?? '')
    } catch (e) { app.toast({ title: 'Could not remove the environment', body: (e as Error).message, tone: 'bad' }) }
  }

  return (
    <div className="fields">
      {envs.length > 0 && (
        <div className="row-gap wrap">
          <select value={value} disabled={disabled} onChange={e => onSelect(e.target.value)}>
            {envs.map(e => <option key={e.name} value={e.name}>{e.name}{e.protected ? ' 🔒' : ''}</option>)}
          </select>
          {current && (
            <label className="check" title="Applying asks you to type the environment's name">
              <input type="checkbox" checked={current.protected} disabled={disabled} onChange={e => setProtected(e.target.checked)} /> Protected
            </label>
          )}
          {current && <button className="btn small ghost danger" disabled={disabled} onClick={remove} title="Forget this environment"><Icon name="trash" size={13} /></button>}
          {!adding && <button className="btn small" disabled={disabled} onClick={() => setAdding(true)}><Icon name="plus" size={13} /> Add</button>}
        </div>
      )}
      {adding && (
        <div className="mig-add">
          <div className="field-row">
            <label className="field grow-0">
              <span className="label">New environment</span>
              <input value={name} placeholder="Dev, Stg, Preprod, Prod…" disabled={disabled || saving} autoFocus={envs.length > 0}
                onChange={e => { setName(e.target.value); setProt(defaultProtected(e.target.value)) }} />
            </label>
            <label className="check" title="Applying asks you to type the environment's name">
              <input type="checkbox" checked={prot} disabled={disabled || saving} onChange={e => setProt(e.target.checked)} /> Protected
            </label>
          </div>
          <label className="field">
            <span className="label">Connection string for this DbContext</span>
            <input className="mono small-input" type="password" autoComplete="off" value={conn} disabled={disabled || saving}
              placeholder="Server=…;Database=…;User Id=…;Password=…;" onChange={e => setConn(e.target.value)} />
          </label>
          <div className="row-gap">
            <button className="btn small primary" disabled={disabled || saving || !name.trim() || !conn.trim()} onClick={add}>
              {saving ? <span className="spinner small" /> : <Icon name="check" size={13} />} Save environment
            </button>
            {envs.length > 0 && <button className="btn small ghost" onClick={() => setAdding(false)}>Cancel</button>}
          </div>
        </div>
      )}
    </div>
  )
}

/** The connection string of one context in one environment: where it points, reveal, edit; asked for on first use. */
function Connection({ repo, env, ctx, environment, disabled, onSaved }: {
  repo: string; env: string; ctx: EfContextInfo; environment: DbEnvironmentView; disabled: boolean; onSaved(envs: DbEnvironmentView[]): void
}) {
  const app = useApp()
  const target = environment.targets[ctx.id]
  const [editing, setEditing] = useState(!target)
  const [revealed, setRevealed] = useState<string | null>(null)
  const [showPassword, setShowPassword] = useState(false)
  const [draft, setDraft] = useState('')
  const [saving, setSaving] = useState(false)

  const fetchIt = async () => (revealed ?? (await api.migrationConnection(repo, env, ctx.id)).connectionString)

  const reveal = async () => {
    if (revealed !== null) { setRevealed(null); setShowPassword(false); return }
    try { setRevealed(await fetchIt()) } catch (e) { app.toast({ title: 'Could not read the connection string', body: (e as Error).message, tone: 'bad' }) }
  }

  const edit = async () => {
    try {
      setDraft(target ? await fetchIt() : '')
      setEditing(true)
    } catch (e) { app.toast({ title: 'Could not read the connection string', body: (e as Error).message, tone: 'bad' }) }
  }

  const saveIt = async () => {
    setSaving(true)
    try {
      onSaved(await api.saveMigrationConnection(repo, env, ctx.id, draft))
      setEditing(false)
      setRevealed(null)
      setDraft('')
    } catch (e) {
      app.toast({ title: 'Could not save the connection string', body: (e as Error).message, tone: 'bad' })
    } finally {
      setSaving(false)
    }
  }

  if (editing)
    return (
      <div className="fields">
        {!target && <div className="callout info small">First use of <strong>{env}</strong> for <strong>{ctx.name}</strong>: enter its connection string. It's stored encrypted for your Windows user, outside the repo.</div>}
        <input className="mono small-input" type={showPassword ? 'text' : 'password'} autoComplete="off" value={draft} disabled={disabled || saving} autoFocus
          placeholder="Server=…;Database=…;User Id=…;Password=…;" onChange={e => setDraft(e.target.value)} />
        <div className="row-gap">
          <button className="btn small primary" disabled={disabled || saving || !draft.trim()} onClick={saveIt}>
            {saving ? <span className="spinner small" /> : <Icon name="check" size={13} />} Save
          </button>
          <label className="check small"><input type="checkbox" checked={showPassword} onChange={e => setShowPassword(e.target.checked)} /> Show</label>
          {target && <button className="btn small ghost" onClick={() => { setEditing(false); setDraft('') }}>Cancel</button>}
        </div>
      </div>
    )

  return (
    <div className="fields">
      <div className="row-gap wrap">
        {target?.error
          ? <span className="tone-bad small">{target.error}</span>
          : <span><span className="mono">{target!.database || '(default database)'}</span> <span className="muted">on</span> <span className="mono">{target!.server}</span> <span className="muted">as</span> <span className="mono">{target!.user}</span></span>}
        <span className="grow" />
        <button className="btn small ghost" disabled={disabled} onClick={reveal}><Icon name={revealed !== null ? 'close' : 'search'} size={13} /> {revealed !== null ? 'Hide' : 'Show'}</button>
        <button className="btn small" disabled={disabled} onClick={edit}><Icon name="edit" size={13} /> Edit</button>
      </div>
      {revealed !== null && (
        <div className="row-gap wrap">
          <code className="mig-conn">{showPassword ? revealed : maskPassword(revealed)}</code>
          <label className="check small"><input type="checkbox" checked={showPassword} onChange={e => setShowPassword(e.target.checked)} /> Show password</label>
        </div>
      )}
    </div>
  )
}

function ResultCard({ run, ctxName, disabled, canApply, onScript, onApply, onRefresh }: {
  run: MigrationRun; ctxName: string; disabled: boolean; canApply: boolean; onScript(): void; onApply(): void; onRefresh(): void
}) {
  const [copied, setCopied] = useState(false)
  const applied = run.migrations.filter(m => m.applied).length
  const pending = run.migrations.filter(m => !m.applied)
  const title = run.action === 'apply' ? (run.ok ? 'Applied' : 'Apply failed') : 'Pending migrations'

  const copySql = async () => {
    if (!run.sql) return
    await navigator.clipboard.writeText(run.sql)
    setCopied(true)
    window.setTimeout(() => setCopied(false), 2000)
  }

  return (
    <section className="card">
      <div className="release-head">
        <h2>{title}</h2>
        <span className="muted small">{ctxName} · {run.environment} · {new Date(run.startedAt).toLocaleTimeString()} · {run.seconds.toFixed(0)}s</span>
        <span className="grow" />
        <button className="btn small ghost" disabled={disabled} onClick={onRefresh}><Icon name="refresh" size={13} /> Check again</button>
      </div>
      {run.target && !run.target.error && (
        <div className="small"><span className="mono">{run.target.database}</span> <span className="muted">on</span> <span className="mono">{run.target.server}</span> <span className="muted">as</span> <span className="mono">{run.target.user}</span></div>
      )}
      {run.error && <div className="callout bad small mig-error">{run.error}</div>}
      {run.warnings.length > 0 && <div className="callout warn small"><ul>{run.warnings.map(w => <li key={w}>{w}</li>)}</ul></div>}
      {run.action === 'apply' && run.applied.length > 0 && (
        <div className="callout info small">Applied {run.applied.length}: <span className="mono">{run.applied.join(', ')}</span></div>
      )}

      {run.migrations.length > 0 && (
        <>
          <div className="small">
            <strong>{applied}</strong> applied · <strong className={pending.length ? 'tone-warn' : 'tone-ok'}>{pending.length}</strong> pending
            {run.lastApplied && <span className="muted"> · last applied <span className="mono">{run.lastApplied}</span></span>}
          </div>
          {pending.length === 0
            ? <div className="callout info small"><Icon name="check" size={13} /> The database is up to date with the code in your working copy.</div>
            : (
              <ul className="mig-list">
                {pending.map(m => (
                  <li key={m.id}><span className="muted mono small">{migrationDate(m.id)}</span> <span className="mono">{m.name}</span></li>
                ))}
              </ul>
            )}
        </>
      )}

      {(canApply || run.sql) && (
        <div className="release-actions">
          <span className="grow" />
          {canApply && <button className="btn" disabled={disabled} onClick={onScript}><Icon name="code" size={14} /> Show SQL</button>}
          {canApply && (
            <button className="btn danger-solid" disabled={disabled} onClick={onApply}>
              <Icon name="play" size={14} /> Apply {pending.length} migration{pending.length === 1 ? '' : 's'}…
            </button>
          )}
        </div>
      )}

      {run.sql && (
        <details open>
          <summary className="small">SQL ({run.sql.split('\n').length} lines) <button className="btn small ghost" onClick={e => { e.preventDefault(); copySql() }}>
            <Icon name={copied ? 'check' : 'copy'} size={13} /> {copied ? 'Copied' : 'Copy'}</button></summary>
          <pre className="log tall">{run.sql}</pre>
        </details>
      )}

      {run.log.length > 0 && (
        <details open={!run.ok}>
          <summary className="small muted">dotnet ef output ({run.commands.length} command{run.commands.length === 1 ? '' : 's'})</summary>
          <pre className="log tall">{run.log.join('\n')}</pre>
        </details>
      )}
    </section>
  )
}

function ApplyDialog({ run, ctxName, isProtected, onCancel, onApply }: {
  run: MigrationRun; ctxName: string; isProtected: boolean; onCancel(): void; onApply(): void
}) {
  const [typed, setTyped] = useState('')
  const ok = !isProtected || typed.trim().toLowerCase() === run.environment.toLowerCase()
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') onCancel() }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [onCancel])

  return (
    <div className="modal-backdrop" onMouseDown={e => { if (e.target === e.currentTarget) onCancel() }}>
      <div className="modal destructive" role="dialog" aria-modal="true">
        <div className="modal-head">
          <h2>Apply {run.pending.length} migration{run.pending.length === 1 ? '' : 's'} to {run.environment}?</h2>
          <button className="icon-btn" onClick={onCancel} aria-label="Close"><Icon name="close" /></button>
        </div>
        <div className="modal-body">
          <dl className="mig-dl">
            <dt>Repository</dt><dd>{run.repo}</dd>
            <dt>DbContext</dt><dd>{ctxName}</dd>
            <dt>Database</dt><dd className="mono">{run.target?.database}</dd>
            <dt>Server</dt><dd className="mono">{run.target?.server}</dd>
            <dt>Login</dt><dd className="mono">{run.target?.user}</dd>
          </dl>
          <div className="plan">
            <div className="plan-head">In this order</div>
            <ol className="mig-plan">{run.pending.map(id => <li key={id} className="mono small">{id}</li>)}</ol>
          </div>
          <p className="muted small">
            Runs <span className="mono">dotnet ef database update {run.pending[run.pending.length - 1]}</span> after checking that the pending list is still
            exactly this one. A migration that appears in the meantime is not applied. Once started it runs to completion.
          </p>
          {isProtected && (
            <label className="confirm">
              <span>{run.environment} is protected. Type <strong>{run.environment}</strong> to confirm.</span>
              <input value={typed} autoFocus onChange={e => setTyped(e.target.value)} onKeyDown={e => { if (e.key === 'Enter' && ok) onApply() }} />
            </label>
          )}
        </div>
        <div className="modal-foot">
          <button className="btn" onClick={onCancel}>Cancel</button>
          <button className="btn danger-solid" disabled={!ok} onClick={onApply} autoFocus={!isProtected}>
            <Icon name="play" size={14} /> Apply to {run.environment}
          </button>
        </div>
      </div>
    </div>
  )
}
