// Renders the real UI (Vite dev server) against mock API data and saves README screenshots (dark mode).
// usage: npm run dev in web/, then here: npm install && node shoot.mjs [outDir] [baseUrl]
import { chromium } from 'playwright-core'
import { mkdirSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { state, reviews, releaseSummary, migrationRepo, migrationPending, migrationScript } from './fixtures.mjs'

const out = process.argv[2] ?? join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'docs', 'screenshots')
const base = process.argv[3] ?? 'http://localhost:5173'
mkdirSync(out, { recursive: true })

const browser = await chromium.launch(process.env.CHROME_PATH ? { executablePath: process.env.CHROME_PATH } : { channel: 'chrome' }) // installed Chrome, no download
// the UI follows prefers-color-scheme
const ctx = await browser.newContext({ viewport: { width: 1360, height: 860 }, deviceScaleFactor: 1.5, colorScheme: 'dark' })

// no server: fake the SSE stream so the reviews state arrives like it does live
await ctx.addInitScript((rv) => {
  try { localStorage.clear(); sessionStorage.clear() } catch {}
  class FakeES {
    constructor() { this.l = {}; setTimeout(() => { this.emit('open', {}); this.emit('reviews', { data: JSON.stringify(rv) }) }, 30) }
    addEventListener(t, f) { (this.l[t] ??= []).push(f) }
    emit(t, e) { (this.l[t] ?? []).forEach(f => f(e)) }
    close() {}
  }
  window.EventSource = FakeES
}, reviews)

const json = (body) => ({ status: 200, contentType: 'application/json', body: JSON.stringify(body) })
await ctx.route('**/api/**', (route) => {
  const url = new URL(route.request().url())
  const p = url.pathname
  if (p === '/api/state' || p === '/api/refresh') return route.fulfill(json(state))
  if (p === '/api/reviews') return route.fulfill(json(reviews))
  if (p === '/api/release/summary' || p === '/api/release/commits') return route.fulfill(json(releaseSummary))
  if (p === '/api/migrations/state') return route.fulfill(json({}))
  if (p === '/api/migrations/repo') return route.fulfill(json(migrationRepo))
  if (p === '/api/migrations/pending') return route.fulfill(json(migrationPending))
  if (p === '/api/migrations/script') return route.fulfill(json(migrationScript))
  if (p === '/api/journal') return route.fulfill(json([]))
  if (p === '/api/visible') return route.fulfill({ status: 204 })
  return route.fulfill(json({}))
})

const page = await ctx.newPage()
const settle = () => page.waitForTimeout(400)
const nav = (label) => page.locator('.nav-btn', { hasText: label }).click()

// 1. board
await page.goto(base + '/')
await page.waitForSelector('.ticket-row')
await settle()
await page.screenshot({ path: join(out, 'board.png') })

// 2. PR reviews page with a re-review expanded
await nav('PR reviews')
await page.locator('.review-pr-row', { hasText: '#918' }).click()
await page.waitForSelector('.request-list')
await settle()
await page.screenshot({ path: join(out, 'pr-review.png'), fullPage: true })

// 3. Release page with Claude's summary
await nav('Release')
await page.locator('.release').getByRole('button', { name: 'All', exact: true }).click()
await page.getByRole('button', { name: /Summarise changes with Claude/ }).click()
await page.waitForSelector('.release-preview')
await settle()
await page.screenshot({ path: join(out, 'release.png'), fullPage: true })

// 4. Migrations page: a DbContext's pending migrations in an environment, with the SQL
await nav('Migrations')
await page.locator('.migrations select').first().selectOption('api')
await page.waitForSelector('.mig-contexts')
await page.locator('.migrations select').nth(1).selectOption('Stg')
await page.getByRole('button', { name: /View pending migrations/ }).click()
await page.waitForSelector('.mig-list')
await page.getByRole('button', { name: /Show SQL/ }).click()
await page.waitForSelector('pre.log')
await settle()
await page.screenshot({ path: join(out, 'migrations.png'), fullPage: true })

await browser.close()
console.log('saved to', out)
