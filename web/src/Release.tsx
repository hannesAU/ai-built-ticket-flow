import { useEffect, useRef, useState } from 'react'
import { api, ReleaseRepoView, ReleaseResult } from './api'
import { useApp } from './store'
import { Empty, Icon } from './ui'

type Kind = 'commits' | 'summary'

const PICK_KEY = 'ticketflow.release.repos'
const FETCH_KEY = 'ticketflow.release.fetch'

function load<T>(key: string, fallback: T): T {
  try { const v = localStorage.getItem(key); return v === null ? fallback : JSON.parse(v) } catch { return fallback }
}
function save(key: string, value: unknown) {
  try { localStorage.setItem(key, JSON.stringify(value)) } catch { /* storage unavailable */ }
}

interface Group { title: string; items: string[] }

/** "- repo" starts a group, "-- change" is an item under it (the server's text format). */
function parseGroups(text: string): Group[] {
  const groups: Group[] = []
  for (const raw of text.split('\n')) {
    const line = raw.trim()
    if (!line) continue
    if (line.startsWith('--')) {
      const item = line.replace(/^--\s*/, '')
      if (groups.length === 0) groups.push({ title: '', items: [] })
      groups[groups.length - 1].items.push(item)
    } else {
      groups.push({ title: line.replace(/^-\s*/, ''), items: [] })
    }
  }
  return groups
}

const esc = (s: string) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;')

function toHtml(groups: Group[]): string {
  const li = (g: Group) =>
    `<li><b>${esc(g.title)}</b>${g.items.length ? `<ul>${g.items.map(i => `<li>${esc(i)}</li>`).join('')}</ul>` : ''}</li>`
  return `<ul>${groups.map(li).join('')}</ul>`
}

function toPlain(groups: Group[]): string {
  return groups.map(g => [`• ${g.title}`, ...g.items.map(i => `    ◦ ${i}`)].join('\n')).join('\n') + '\n'
}

/**
 * Release: what the ticked repos have on their default branch since the last release tag, as a text to paste into Slack.
 * Nothing runs until a button is pressed (no polling); "Fetch first" fetches origin's default branch and tags just before.
 */
export function ReleaseView() {
  const app = useApp()
  const repos = app.state?.repos ?? []
  const [picked, setPicked] = useState<string[]>(() => load<string[]>(PICK_KEY, []))
  const [fetchFirst, setFetchFirst] = useState<boolean>(() => load(FETCH_KEY, true))
  const [busy, setBusy] = useState<Kind | null>(null)
  const [startedAt, setStartedAt] = useState(0)
  const [result, setResult] = useState<{ kind: Kind; res: ReleaseResult } | null>(null)
  const [text, setText] = useState('')
  const [copied, setCopied] = useState(false)
  const [editing, setEditing] = useState(false)
  const abort = useRef<AbortController | null>(null)
  const previewRef = useRef<HTMLDivElement>(null)
  const [, tick] = useState(0)

  useEffect(() => save(PICK_KEY, picked), [picked])
  useEffect(() => save(FETCH_KEY, fetchFirst), [fetchFirst])
  useEffect(() => {
    if (!busy) return
    const t = window.setInterval(() => tick(x => x + 1), 1000)
    return () => window.clearInterval(t)
  }, [busy])

  // only repos that are still configured count (a remembered pick may have been removed in Settings)
  const selected = repos.filter(r => picked.includes(r.name)).map(r => r.name)
  const toggle = (name: string, on: boolean) => setPicked(p => (on ? [...p.filter(x => x !== name), name] : p.filter(x => x !== name)))
  const claudeMissing = app.reviews?.claudeError && !app.reviews.claudePath ? app.reviews.claudeError : undefined
  const info: Record<string, ReleaseRepoView> = Object.fromEntries((result?.res.repos ?? []).map(r => [r.repo, r]))

  const run = async (kind: Kind) => {
    const ctl = new AbortController()
    abort.current = ctl
    setBusy(kind)
    setStartedAt(Date.now())
    setCopied(false)
    try {
      const res = await (kind === 'commits' ? api.releaseCommits : api.releaseSummary)(selected, fetchFirst, ctl.signal)
      setResult({ kind, res })
      setText(res.text)
      setEditing(false)
    } catch (e) {
      if (!ctl.signal.aborted)
        app.toast({ title: kind === 'commits' ? 'Could not list commits' : 'Could not summarise the changes', body: (e as Error).message, tone: 'bad' })
    } finally {
      if (abort.current === ctl) abort.current = null
      setBusy(null)
    }
  }

  // copied as rich text (HTML lists) so Slack pastes real bullets, with a plain-text fallback for other targets
  const copy = async () => {
    const groups = parseGroups(text)
    try {
      await navigator.clipboard.write([new ClipboardItem({
        'text/html': new Blob([toHtml(groups)], { type: 'text/html' }),
        'text/plain': new Blob([toPlain(groups)], { type: 'text/plain' }),
      })])
    } catch {
      // older browsers: copy the rendered list itself, which carries its formatting
      const node = previewRef.current
      const sel = window.getSelection()
      if (node && sel) {
        const range = document.createRange()
        range.selectNodeContents(node)
        sel.removeAllRanges()
        sel.addRange(range)
        document.execCommand('copy')
        sel.removeAllRanges()
      }
    }
    setCopied(true)
    window.setTimeout(() => setCopied(false), 2000)
  }

  const secs = busy ? Math.max(0, Math.round((Date.now() - startedAt) / 1000)) : 0
  const res = result?.res

  return (
    <div className="page release">
      <div className="page-head">
        <h1>Release</h1>
      </div>
      <p className="muted lead">
        What's on each repo's default branch since its last release tag, as text to paste into Slack. This doesn't create a release, and
        nothing runs until you press a button.
      </p>

      {repos.length === 0 ? (
        <Empty icon="tag" title="No repositories configured">
          Add your repos under Settings → Repositories.
          <div style={{ marginTop: 10 }}><button className="btn small" onClick={() => app.setView('settings')}><Icon name="gear" size={13} /> Settings</button></div>
        </Empty>
      ) : (
        <section className="card">
          <div className="release-head">
            <h2>Repositories</h2>
            <span className="grow" />
            <button className="btn small ghost" onClick={() => setPicked(repos.map(r => r.name))}>All</button>
            <button className="btn small ghost" onClick={() => setPicked([])}>None</button>
          </div>
          <div className="release-repos">
            {repos.map(r => {
              const i = info[r.name]
              return (
                <label key={r.name} className="check release-repo" title={r.error}>
                  <input type="checkbox" checked={picked.includes(r.name)} disabled={busy !== null} onChange={e => toggle(r.name, e.target.checked)} />
                  <span className="release-repo-name">{r.name}</span>
                  {i && (i.error
                    ? <span className="muted small tone-warn" title={i.error}>no release tag</span>
                    : <span className="muted small" title={`${i.commits} commits on ${i.baseRef} since ${i.tag}${i.tagDate ? ` (${new Date(i.tagDate).toLocaleDateString()})` : ''}`}>
                        <span className="mono">{i.tag}</span> · {i.commits === 0 ? 'up to date' : `${i.commits} new`}
                      </span>)}
                </label>
              )
            })}
          </div>
          <div className="release-actions">
            <label className="check" title="git fetch --tags origin <default branch> in each ticked repo first, so new commits and release tags are seen">
              <input type="checkbox" checked={fetchFirst} disabled={busy !== null} onChange={e => setFetchFirst(e.target.checked)} /> Fetch first
            </label>
            <span className="grow" />
            <button className="btn" disabled={selected.length === 0 || busy !== null} onClick={() => run('commits')}>
              {busy === 'commits' ? <span className="spinner small" /> : <Icon name="board" size={14} />} List commits
            </button>
            <button className="btn primary" disabled={selected.length === 0 || busy !== null || !!claudeMissing}
              title={claudeMissing ?? 'Claude Code reads the commit messages (no tools, no file access) and writes one line per change'}
              onClick={() => run('summary')}>
              {busy === 'summary' ? <span className="spinner small" /> : <Icon name="spark" size={14} />} Summarise changes with Claude
            </button>
          </div>
          {claudeMissing && <div className="callout warn small">{claudeMissing}</div>}
          {busy && (
            <div className="release-busy muted small">
              <span className="spinner small" />
              {busy === 'summary' ? 'Claude is summarising' : 'Reading commits'} {selected.length === 1 ? selected[0] : `${selected.length} repos`}
              {fetchFirst ? ' (after a fetch)' : ''} · {Math.floor(secs / 60)}:{String(secs % 60).padStart(2, '0')}
              {busy === 'summary' && (
                <button className="btn small ghost danger" onClick={() => abort.current?.abort()}><Icon name="stop" size={13} /> Cancel</button>
              )}
            </div>
          )}
        </section>
      )}

      {result && res && (
        <section className="card">
          <div className="release-head">
            <h2>{result.kind === 'commits' ? 'Commits since the last release' : 'Summary by Claude'}</h2>
            <span className="muted small">
              {result.kind === 'summary' && res.model ? `${res.model} · ` : ''}{res.seconds.toFixed(0)}s
              {res.costUsd != null ? ` · $${res.costUsd.toFixed(3)}` : ''}
            </span>
            <span className="grow" />
            {text !== res.text && <button className="btn small ghost" onClick={() => setText(res.text)} title="Undo your edits">Reset</button>}
            <button className="btn small" onClick={() => setEditing(e => !e)}>
              <Icon name={editing ? 'check' : 'edit'} size={13} /> {editing ? 'Done' : 'Edit'}
            </button>
            <button className="btn small primary" onClick={copy} title="Copies formatted text: bulleted lists paste as lists in Slack">
              <Icon name={copied ? 'check' : 'copy'} size={13} /> {copied ? 'Copied' : 'Copy'}
            </button>
          </div>
          {res.warnings.length > 0 && (
            <div className="callout warn small"><ul>{res.warnings.map(w => <li key={w}>{w}</li>)}</ul></div>
          )}
          {editing ? (
            <>
              <textarea className="mono release-text" value={text} spellCheck={false} autoFocus
                rows={Math.min(30, Math.max(6, text.split('\n').length + 1))} onChange={e => setText(e.target.value)} />
              <p className="muted small">A line starting with <span className="mono">- </span> is a repository, <span className="mono">-- </span> a change under it.</p>
            </>
          ) : (
            <div ref={previewRef} className="release-preview">
              <ul>
                {parseGroups(text).map((g, i) => (
                  <li key={i}>
                    <strong>{g.title}</strong>
                    {g.items.length > 0 && <ul>{g.items.map((it, j) => <li key={j}>{it}</li>)}</ul>}
                  </li>
                ))}
              </ul>
            </div>
          )}
          <p className="muted small">Copy pastes as formatted bullets in Slack. Release tags match <span className="mono">v[0-9]*</span> unless a repo sets
            its own pattern under Settings → Repositories.</p>
        </section>
      )}
    </div>
  )
}
