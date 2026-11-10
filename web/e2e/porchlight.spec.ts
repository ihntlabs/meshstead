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

test('two_people_private_and_shared', async ({ browser }) => {
  const jeff = await personContext(() => browser.newContext())
  const amanda = await personContext(() => browser.newContext())

  // 1. Jeff completes setup and registers a passkey.
  await jeff.page.goto('/setup#token=e2e-setup-token')
  await expect(jeff.page).toHaveURL(/\/setup$/) // the page takes the token out of the address bar
  await jeff.page.getByLabel('What should we call your group?').fill('The Johnsons')
  await jeff.page.getByLabel('Your name').fill('Jeff')
  await jeff.page.getByRole('button', { name: 'Set up and create my passkey' }).click()
  await expect(jeff.page.getByText('Pick a room')).toBeVisible()

  // 2. As admin he creates agent jules (echo provider) and adds Amanda, copying her invite link.
  await jeff.page.getByRole('link', { name: 'Agents' }).click()
  await jeff.page.getByLabel('Name', { exact: true }).fill('Jules')
  await jeff.page.getByLabel('Id', { exact: true }).fill('jules')
  await jeff.page.getByLabel('Provider').click()
  await jeff.page.getByRole('option', { name: 'echo' }).click()
  await jeff.page.getByLabel('Model').fill('echo-1')
  await jeff.page.getByLabel('Persona (SOUL.md)').fill('# Jules\nWarm and direct.')
  await jeff.page.getByRole('button', { name: 'Create agent' }).click()
  await expect(jeff.page.getByText('Jules saved.')).toBeVisible()

  await jeff.page.getByRole('link', { name: 'People' }).click()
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
  await jeff.page.getByRole('link', { name: 'Shared rooms' }).click()
  await jeff.page.getByLabel('Name', { exact: true }).fill('Family')
  await jeff.page.getByRole('checkbox').nth(0).check() // people are listed alphabetically: Amanda, Jeff
  await jeff.page.getByRole('checkbox').nth(1).check()
  await jeff.page.getByRole('checkbox').nth(2).check() // Jules
  await jeff.page.getByRole('button', { name: 'Create room' }).click()
  await expect(jeff.page.getByText('Family created.')).toBeVisible()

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
  await expect(jeff.page.getByRole('link', { name: 'People' })).toBeVisible() // still the admin, still Jeff

  await jeff.context.close()
  await amanda.context.close()
})
