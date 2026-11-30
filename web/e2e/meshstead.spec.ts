import { mkdirSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { type BrowserContext, expect, type Page, test } from '@playwright/test'

/** A browser context with its own Chromium virtual authenticator (a passkey store). */
async function personContext(newContext: () => Promise<BrowserContext>) {
  const context = await newContext()
  const page = await context.newPage()
  const cdp = await context.newCDPSession(page)
  await cdp.send('WebAuthn.enable')
  await cdp.send('WebAuthn.addVirtualAuthenticator', {
    options: { protocol: 'ctap2', transport: 'internal', hasResidentKey: true, hasUserVerification: true, isUserVerified: true },
  })
  return { context, page }
}

async function send(page: Page, text: string) {
  const composer = page.getByLabel('Message', { exact: true })
  await composer.fill(text)
  await composer.press('Enter')
}

type Person = Awaited<ReturnType<typeof personContext>>

/** Opens a settings page the way a person does: the menu under their name, then Settings, then the page. */
async function openSettings(page: Page, link: string) {
  await page.getByRole('button', { name: /Jeff/ }).last().click()
  await page.getByRole('menuitem', { name: 'Settings' }).click()
  await page.getByRole('navigation', { name: 'Settings' }).first().getByRole('link', { name: link, exact: true }).click()
}

const port = Number(process.env.MESHSTEAD_E2E_PORT ?? 5180)

/** Written by start-host.sh: whether the e2e sandbox (the workspace tools) actually started on this host. */
const sandboxAvailable = (() => {
  try {
    return readFileSync(fileURLToPath(new URL('./.sandbox-available.local', import.meta.url)), 'utf8').trim() === 'yes'
  } catch {
    return false
  }
})()

// One install per run: the first test sets it up, and the rest go on with the same two people (their passkeys live
// in these browser contexts). So the tests run in order, and a failure skips the ones after it.
test.describe.configure({ mode: 'serial' })
let jeff: Person
let amanda: Person

test.afterAll(async () => {
  await jeff?.context.close()
  await amanda?.context.close()
})

async function openRoom(page: Page, name: string) {
  await page.goto('/')
  await page.getByRole('navigation', { name: 'Rooms' }).getByRole('button', { name, exact: true }).click()
}

/** Jules's replies on the page. */
const julesSaid = (page: Page) => page.getByRole('article', { name: 'Jules said' })

/** Jeff ticks these tools for Jules (and keeps any already ticked). */
async function tickTools(page: Page, ...tools: string[]) {
  await page.goto('/admin/agents')
  await expect(page.getByLabel('Id', { exact: true })).toHaveValue('jules') // the form has loaded Jules
  for (const tool of tools) {
    // Tools sit in collapsed groups: open the tool's group first.
    const group = page.locator('[data-tool-group]').filter({ has: page.locator(`#agent-tool-${tool}`) })
    const opener = group.locator('[data-group-open]')
    if ((await opener.getAttribute('aria-expanded')) !== 'true') await opener.click()
    await page.locator(`#agent-tool-${tool}`).check()
  }
  const saved = page.waitForResponse((r) => r.url().endsWith('/api/agents/jules') && r.request().method() === 'PUT')
  await page.getByRole('button', { name: 'Save changes' }).click()
  expect((await saved).ok()).toBe(true)
}

test('two_people_private_and_shared', async ({ browser }) => {
  jeff = await personContext(() => browser.newContext())
  amanda = await personContext(() => browser.newContext())

  // 1. Jeff completes setup and registers a passkey.
  await jeff.page.goto('/setup#token=e2e-setup-token')
  await expect(jeff.page).toHaveURL(/\/setup$/) // the page takes the token out of the address bar
  await jeff.page.getByLabel('What should we call your organization, circle or team?').fill('The Johnsons')
  await jeff.page.getByLabel('Your name').fill('Jeff')
  await jeff.page.getByRole('button', { name: 'Set up', exact: true }).click()
  await jeff.page.getByRole('button', { name: 'Create my passkey' }).click()
  await expect(jeff.page.getByText('Pick a room')).toBeVisible()

  // 2. As admin he creates agent jules (echo provider) and adds Amanda, copying her invite link.
  await openSettings(jeff.page, 'Agents')
  await jeff.page.getByLabel('Name', { exact: true }).fill('Jules')
  await jeff.page.getByLabel('Id', { exact: true }).fill('jules')
  await jeff.page.getByLabel('Provider', { exact: true }).click()
  await jeff.page.getByRole('option', { name: 'echo' }).click()
  await jeff.page.getByLabel('Model').fill('echo-1')
  await jeff.page.getByLabel('Persona (SOUL.md)').fill('# Jules\nWarm and direct.')
  await jeff.page.getByRole('button', { name: 'Create agent' }).click()
  await expect(jeff.page.getByText('Jules saved.')).toBeVisible()

  await jeff.page.getByRole('link', { name: 'People' }).click()
  await expect(jeff.page).toHaveURL(/\/admin\/people$/) // the Agents page has a Name field too
  await jeff.page.getByLabel('Name', { exact: true }).fill('Amanda')
  await jeff.page.getByRole('button', { name: 'Add and get invite link' }).click()
  const inviteLink = await jeff.page.getByLabel('Invite link for Amanda').inputValue()
  expect(inviteLink).toMatch(/\/register\?code=/)

  // 3. Amanda, in her own browser, opens the link and registers.
  await amanda.page.goto(inviteLink)
  await amanda.page.getByRole('button', { name: 'Create my passkey' }).click()
  await expect(amanda.page.getByRole('navigation', { name: 'Rooms' })).toBeVisible()

  // 4. Each opens a private room with Jules, posts, and sees the echo.
  for (const [who, text] of [[jeff, 'hi from jeff'], [amanda, 'hi from amanda']] as const) {
    await who.page.goto('/')
    await who.page.getByRole('navigation', { name: 'Rooms' }).getByRole('button', { name: 'Jules' }).click()
    await send(who.page, text)
    await expect(who.page.getByText(`echo: [${who === jeff ? 'Jeff' : 'Amanda'}] ${text}`)).toBeVisible()
  }
  // (Private-room isolation is proven by the .NET leak suite; a check here could not fail,
  // because the client already ignores events for threads it does not have open.)

  // 5. Jeff creates "Family" with both of them and Jules; Amanda posts, Jeff sees it live.
  await openSettings(jeff.page, 'Shared rooms')
  await jeff.page.getByLabel('Name', { exact: true }).fill('Family')
  await jeff.page.getByRole('checkbox').nth(0).check() // people are listed alphabetically: Amanda, Jeff
  await jeff.page.getByRole('checkbox').nth(1).check()
  await jeff.page.getByRole('checkbox').nth(2).check() // Jules
  await jeff.page.getByRole('button', { name: 'Create room' }).click()
  await expect(jeff.page.getByText('Family created.')).toBeVisible()

  await jeff.page.getByRole('link', { name: 'Back to chats' }).click()
  await jeff.page.getByRole('navigation', { name: 'Rooms' }).getByRole('button', { name: 'Family' }).click()
  await expect(jeff.page.getByText('Mention Jules to ask.')).toBeVisible() // nobody listening yet
  await send(jeff.page, '@jules weekend plans?')
  await expect(jeff.page.getByText('echo: [Jeff] @jules weekend plans?')).toBeVisible()
  await expect(jeff.page.getByText('Jules is listening')).toBeVisible()

  await amanda.page.goto('/')
  await amanda.page.getByRole('navigation', { name: 'Rooms' }).getByRole('button', { name: 'Family' }).click()
  await expect(amanda.page.getByRole('article').getByText('@jules weekend plans?', { exact: true })).toBeVisible() // continued the latest conversation
  await expect(amanda.page.getByText('Jules is listening')).toBeVisible()
  await send(amanda.page, 'hello family')
  await expect(jeff.page.getByRole('article').getByText('hello family', { exact: true })).toBeVisible() // arrived live, no reload

  // Amanda sends Jules away; Jeff's chip goes too, live.
  await amanda.page.getByRole('button', { name: 'Send away' }).click()
  await expect(amanda.page.getByText('Jules stopped listening.')).toBeVisible()
  await expect(jeff.page.getByText('Jules is listening')).toBeHidden()
  await expect(jeff.page.getByText('Mention Jules to ask.')).toBeVisible()

  // 6. Jeff signs out and back in with his passkey.
  await jeff.page.getByRole('button', { name: /Jeff/ }).last().click()
  await jeff.page.getByRole('menuitem', { name: 'Sign out' }).click()
  await expect(jeff.page).toHaveURL(/\/signin$/)
  await jeff.page.getByRole('button', { name: 'Sign in with a passkey' }).click()
  await expect(jeff.page.getByRole('navigation', { name: 'Rooms' })).toBeVisible()
  await openSettings(jeff.page, 'People') // still the admin, still Jeff
  await expect(jeff.page).toHaveURL(/\/admin\/people$/)
})

test('a_model_key_is_saved_and_never_shown', async () => {
  const page = jeff.page
  await page.goto('/')
  await openSettings(page, 'Model keys')
  // Wait for the list: until it has loaded, the page may still switch to the first provider on its own.
  await expect(page.getByRole('button', { name: 'echo', exact: true })).toBeVisible()
  await page.getByRole('button', { name: 'New provider' }).click()
  await expect(page.getByLabel('Name', { exact: true })).toBeEnabled()
  await page.getByLabel('Name', { exact: true }).fill('deepseek')
  await page.getByLabel('Address').fill('https://api.deepseek.example/v1')
  await page.getByLabel('Key', { exact: true }).fill('sk-e2e-SECRET-1234567890')
  await page.getByRole('button', { name: 'Add provider' }).click()
  await expect(page.getByText('deepseek saved.')).toBeVisible()

  await page.reload()
  await page.getByRole('button', { name: 'deepseek', exact: true }).click()
  const key = page.getByLabel('Key', { exact: true })
  await expect(key).toHaveAttribute('placeholder', '•••• 7890')
  await expect(key).toHaveValue('')
  expect(await page.content()).not.toContain('SECRET')
})

test('a_git_connection_is_connected_shown_and_removed_and_network_activity_renders_it', async () => {
  const page = jeff.page
  // The provider edge and the activity read are fixtures: page.route answers them, so the browser drives the real page against a
  // scripted provider, exactly as the task's UI acceptance describes. No token a real service would take: this string only ever
  // reaches the route fixture, never GitHub.
  const fixtureToken = 'github_pat_e2e_fixture_TOKEN_0123456789abcdef0123456789abcdef0123456789'
  let connected = false
  let savedSecret = ''
  const card = (id: string | null) => ({
    id,
    kind: 'github',
    displayName: 'GitHub',
    secretLabel: 'Fine-grained personal access token',
    secretHelp: 'In GitHub, open Settings, then Developer settings, then Personal access tokens.',
    helpUrl: 'https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens',
    account: id ? 'octocat' : null,
    connectedAt: id ? '2026-11-23T12:00:00.000Z' : null,
  })
  await page.route('**/api/me/git/connections**', async (route) => {
    const request = route.request()
    const url = new URL(request.url())
    if (request.method() === 'GET' && url.pathname === '/api/me/git/connections') {
      await route.fulfill({ json: [card(connected ? 'conn-e2e-1' : null)] })
    } else if (request.method() === 'PUT') {
      savedSecret = (request.postDataJSON() as { secret: string }).secret
      connected = true
      await route.fulfill({ json: card('conn-e2e-1') })
    } else if (request.method() === 'DELETE' && url.pathname === '/api/me/git/connections/conn-e2e-1') {
      connected = false
      await route.fulfill({ status: 204 })
    } else {
      await route.fallback()
    }
  })
  await page.route('**/api/network-activity', async (route) => {
    await route.fulfill({
      json: {
        capped: false,
        blocks: [
          {
            id: 'block-e2e-1',
            closedAt: '2026-11-23T12:05:00.000Z',
            agent: 'jules',
            private: true,
            roomId: '00000000-0000-0000-0000-000000000000',
            threadId: '00000000-0000-0000-0000-000000000000',
            refused: 0,
            rows: [{ host: 'github.com', port: 443, count: 2, up: 800, down: 4096, refused: null, cut: null }],
            more: 0,
            moreUp: 0,
            moreDown: 0,
            gitUses: [{ kind: 'github', account: 'octocat', repository: 'octo/work', operation: 'fetch', requests: 2 }],
            moreGitUses: 0,
          },
        ],
      },
    })
  })

  await openSettings(page, 'Connections')
  const githubCard = page.locator('[data-connection="github"]')
  await expect(githubCard).toBeVisible()
  await expect(githubCard.locator('[data-connected]')).toHaveCount(0) // nobody connected yet

  const tokenInput = page.getByLabel('Fine-grained personal access token', { exact: true })
  await tokenInput.fill(fixtureToken)
  await githubCard.getByRole('button', { name: 'Connect', exact: true }).click()
  await expect(githubCard.locator('[data-connected]')).toContainText('Connected as octocat') // the list re-read and shows it
  expect(savedSecret).toBe(fixtureToken) // the PUT carried the typed token, write-only
  await expect(tokenInput).toHaveValue('') // and the field is cleared after the save

  // The token never appears in the page's markup: not in the input, not in the connected card, not anywhere rendered.
  expect(await page.content()).not.toContain(fixtureToken)

  // A reload re-reads the list (the fixture still says connected): the token field stays empty and the token stays unrendered.
  await page.reload()
  await expect(githubCard.locator('[data-connected]')).toContainText('Connected as octocat')
  await expect(tokenInput).toHaveValue('')
  expect(await page.content()).not.toContain(fixtureToken)

  // Removal asks the endpoint by the card's opaque id and the card falls back to unconnected.
  await githubCard.getByRole('button', { name: 'Remove', exact: true }).click()
  await expect(githubCard.locator('[data-connected]')).toHaveCount(0)

  // Network activity renders the brokered Git use with the server's own words: an attempt count, never a claim Git accepted a ref.
  await openSettings(page, 'Network activity')
  const activity = page.locator('[data-block]')
  await expect(activity).toBeVisible()
  await expect(activity.locator('[data-git-use]')).toContainText('github · octocat · fetch · octo/work · 2 brokered requests')
  await expect(activity.locator('[data-row]')).toContainText('github.com:443')
  expect(await page.content()).not.toContain(fixtureToken)
})

test('jules_fetches_a_page', async () => {
  // Through this machine's own non-loopback address, which start-host.sh lists and has the host listen on: web_fetch
  // never connects to loopback, even for a listed host.
  const lan = readFileSync(fileURLToPath(new URL('./.lan-address.local', import.meta.url)), 'utf8').trim()
  await tickTools(jeff.page, 'web_fetch')
  await openRoom(jeff.page, 'Jules')
  await send(jeff.page, `!tool web_fetch {"url":"http://${lan}:${port}/health"}`)
  // The page's whole text is "ok"; a refusal would name the host instead.
  await expect(julesSaid(jeff.page).getByText(/^echo: <tool_output[^>]*>\s*ok\s*<\/tool_output>$/)).toBeVisible()
})

test('amanda_keeps_her_own_list', async () => {
  await tickTools(jeff.page, 'list_read', 'list_add', 'list_done', 'list_clear')

  await openRoom(amanda.page, 'Jules')
  await send(amanda.page, '!tool list_add {"name":"Todo","items":["call mum"]}')
  await expect(julesSaid(amanda.page).filter({ hasText: 'Made the list “Todo”' })).toBeVisible()
  await send(amanda.page, '!tool list_read {"name":"Todo"}')
  await expect(julesSaid(amanda.page).filter({ hasText: 'call mum' })).toBeVisible()

  // Jeff's list_read reads Jeff's lists. The first reply of his that names Todo is that read, and it has no "call mum".
  await openRoom(jeff.page, 'Jules')
  await send(jeff.page, '!tool list_read {"name":"Todo"}')
  const jeffsRead = julesSaid(jeff.page).filter({ hasText: 'Todo' })
  await expect(jeffsRead).toHaveCount(1)
  await expect(jeffsRead).toContainText('There is no list called “Todo”.')
  await expect(jeffsRead).not.toContainText('call mum')
})

test('only_the_person_who_asked_can_approve', async () => {
  await openRoom(jeff.page, 'Family')
  await openRoom(amanda.page, 'Family')
  await send(jeff.page, '@jules !tool list_add {"name":"Shopping","items":["milk"]}')
  for (const who of [jeff, amanda]) {
    await expect(julesSaid(who.page).filter({ hasText: 'Made the list “Shopping”' })).toBeVisible()
  }

  await send(jeff.page, '@jules !tool list_clear {"name":"Shopping"}')
  const card = (page: Page) => page.getByRole('alert').filter({ hasText: 'Jules needs your OK' }).filter({ hasText: 'list_clear' })
  await expect(card(jeff.page).getByRole('button', { name: 'Approve' })).toBeVisible()
  await expect(card(amanda.page)).toContainText('Waiting for Jeff or an admin to decide.')
  await expect(card(amanda.page).getByRole('button')).toHaveCount(0)

  // The typing bubble may be on the page for only a moment, so watch for it from before the click.
  const bubbleSeen = jeff.page.evaluate(
    () =>
      new Promise<boolean>((resolve) => {
        const seen = () => document.querySelector('article[aria-label="Jules is answering"]') !== null
        const observer = new MutationObserver(() => {
          if (seen()) {
            observer.disconnect()
            resolve(true)
          }
        })
        observer.observe(document.body, { childList: true, subtree: true })
        setTimeout(() => {
          observer.disconnect()
          resolve(false)
        }, 20_000)
      }),
  )
  await card(jeff.page).getByRole('button', { name: 'Approve' }).click()
  for (const who of [jeff, amanda]) await expect(card(who.page)).toHaveCount(0)
  expect(await bubbleSeen).toBe(true)
  for (const who of [jeff, amanda]) {
    await expect(julesSaid(who.page).filter({ hasText: 'Deleted “Shopping”' })).toBeVisible()
  }

  // The echo provider reports no tokens: its calls are counted with nothing against them, and no error either.
  // (Wait for the row: before the list has loaded the page shows a skeleton, not a verdict.)
  await jeff.page.goto('/admin/usage')
  await expect(jeff.page.locator('[data-row]').first()).toContainText('echo / echo-1')
  await expect(jeff.page.getByText('No model calls in the last 30 days.')).toHaveCount(0)
  await expect(jeff.page.locator('[data-total] td').last()).toHaveText('0')
  await expect(jeff.page.locator('[data-sonner-toast][data-type="error"]')).toHaveCount(0)
})

test('the_files_panel_shows_what_the_last_turns_changed', async () => {
  // Needs the e2e sandbox (write_file/terminal are not offered without one); start-host.sh writes the marker.
  test.skip(!sandboxAvailable, 'the e2e sandbox did not start on this host (no rootless podman); workspace tools are absent')
  // A turn adds a file, another adds one that a third deletes, and the last one modifies the first:
  // the panel must list the workspace, badge what the latest turn touched, and read a file back - read-only.
  await tickTools(jeff.page, 'write_file', 'terminal')
  await openRoom(jeff.page, 'Jules')
  await send(jeff.page, '!tool write_file {"path":"notes.md","content":"one"}')
  await expect(jeff.page.getByText(/changed 1 file/)).toBeVisible() // measured and settled
  await send(jeff.page, '!tool write_file {"path":"scratch.txt","content":"tmp"}')
  await expect(jeff.page.getByText(/changed 1 file: scratch\.txt/)).toBeVisible()
  await send(jeff.page, '!tool terminal {"command":"rm scratch.txt"}')
  await expect(jeff.page.getByText(/changed 1 file: scratch\.txt/)).toBeVisible() // the deletion, measured
  await send(jeff.page, '!tool write_file {"path":"notes.md","content":"one updated"}')
  await expect(jeff.page.getByText(/changed 1 file: notes\.md/)).toBeVisible()

  await jeff.page.getByRole('button', { name: 'Files', exact: true }).click()
  const filesButton = jeff.page.getByRole('button', { name: 'Files', exact: true })
  const panel = jeff.page.getByRole('complementary', { name: 'Workspace files' })
  await expect(panel).toBeVisible()
  await panel.locator('select').selectOption({ index: 1 }) // Jeff's workspace, worked by Jules (0 is the placeholder)

  const notes = panel.locator('[data-entry="notes.md"]')
  await expect(notes).toBeVisible()
  await expect(notes.getByText('Changed')).toBeVisible() // the last turn modified it
  await expect(panel.locator('[data-entry="scratch.txt"]')).toHaveCount(0) // deleted: not in the folder
  await notes.click()
  await expect(panel.getByText('one updated')).toBeVisible() // the text preview reads the real file
  await expect(panel.locator('a[download]')).toHaveCount(0) // read-only: no download affordance

  const shots = fileURLToPath(new URL('../../.superpowers/sdd/2026-11-21-workspace-changes-and-files-panel/', import.meta.url))
  mkdirSync(shots, { recursive: true })
  await jeff.page.screenshot({ path: `${shots}files-panel-desktop.png` })

  // Closing through the Files toggle gives the opener its caret back.
  await filesButton.click()
  await expect(panel).toBeHidden()
  await expect(filesButton).toBeFocused()

  // The same panel at a phone width: a sheet as wide as the 360px viewport, still showing the badge.
  await jeff.page.setViewportSize({ width: 360, height: 800 })
  await filesButton.click()
  const sheet = jeff.page.locator('[data-slot="sheet-content"]')
  await expect(sheet).toBeVisible()
  await expect(sheet).toHaveClass(/data-\[side=right\]:w-full/)
  await expect(sheet.getByText('Changed')).toBeVisible()
  const box = await sheet.boundingBox()
  expect(box).not.toBeNull()
  // The sheet slides in over 200ms: measure only once the transition has settled, or the box is still translated.
  await expect
    .poll(async () => sheet.evaluate((el) => getComputedStyle(el).transform === 'none'), { timeout: 5000 })
    .toBe(true)
  const settled = await sheet.boundingBox()
  expect(Math.round(settled!.x)).toBe(0) // exactly the viewport: no overlay strip at either side
  expect(Math.round(settled!.width)).toBe(360)
  await jeff.page.screenshot({ path: `${shots}files-panel-phone.png` })
  await jeff.page.setViewportSize({ width: 1280, height: 900 })
})

test('a_new_person_signs_in_with_a_name_and_password', async ({ browser }) => {
  // Jeff adds Bea; she sets a name and password from her link (no passkey), signs out, and signs back in with them.
  await jeff.page.goto('/')
  await openSettings(jeff.page, 'People')
  await expect(jeff.page).toHaveURL(/\/admin\/people$/)
  await jeff.page.getByLabel('Name', { exact: true }).fill('Bea')
  await jeff.page.getByRole('button', { name: 'Add and get invite link' }).click()
  const inviteLink = await jeff.page.getByLabel('Invite link for Bea').inputValue()

  const context = await browser.newContext()
  try {
    const page = await context.newPage()
    await page.goto(inviteLink)
    await page.getByLabel('Sign-in name', { exact: true }).fill('bea.e2e')
    await page.getByLabel('Password', { exact: true }).fill('lantern harbour evening walk')
    await page.getByRole('button', { name: 'Create my sign-in' }).click()
    await expect(page.getByRole('navigation', { name: 'Rooms' })).toBeVisible()

    await page.getByRole('button', { name: /Bea/ }).last().click()
    await page.getByRole('menuitem', { name: 'Sign out' }).click()
    await expect(page).toHaveURL(/\/signin$/)
    await page.getByLabel('Sign-in name', { exact: true }).fill('bea.e2e')
    await page.getByLabel('Password', { exact: true }).fill('lantern harbour evening walk')
    await page.getByRole('button', { name: 'Sign in', exact: true }).click()
    await expect(page.getByRole('navigation', { name: 'Rooms' })).toBeVisible()
    await expect(page.getByRole('button', { name: /Bea/ }).last()).toBeVisible() // signed in as Bea
  } finally {
    await context.close()
  }
})
