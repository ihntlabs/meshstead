# Server state with TanStack Query

Pages that show what the server holds (a list, a setting, a table) read it through TanStack Vue Query. The query
cache keeps the answer, says whether it is loading or failed, and refetches it when it goes stale. A page does not
keep its own `loading`, `loaded` or `error` refs for this.

## A query, or a Pinia store?

Use a **query** when the data is a copy of something the server owns and a refetch gives the truth: admin pages,
settings pages, lists and tables, a person's rules.

Use a **Pinia store** when the state belongs to the client or arrives as a stream: the live chat timeline
(`features/chat/store.ts`), what is typed in the composer, which thread is open. Do not move these into queries.

If a hub event carries data that is merged into local state, that is stream state and stays in the store. If an event
only means "this changed", it invalidates a query (see below).

## The pieces

- `client.ts` builds the query client (`createQueryClient`) and exports the app's one instance (`queryClient`), which
  `main.ts` installs. Answers stay fresh for 30 seconds, a failed query is retried once, and a 401, 403 or 404 is never
  retried. The window refetches stale answers when it regains focus.
- `keys.ts` holds every query key, as a function.
- `hubInvalidation.ts` says which hub events make which keys stale.
- A feature's fetchers stay in its own `api.ts`, and use the `api` helper, so a failure arrives as an `ApiError`.

## Add a query

1. **Fetcher.** Add it to the feature's `api.ts`, next to the others.
2. **Key.** Add it to `keys.ts`, in the group for that kind of thing (add a group if there is none). Keys go from
   general to specific, because invalidating a key also invalidates every key that starts with it. Put anything the
   answer depends on (an id, a filter) in the key as a function argument.

   ```ts
   export const keys = {
     providers: {
       root: () => ['providers'] as const,
       list: () => ['providers', 'list'] as const,
       one: (id: string) => ['providers', 'one', id] as const,
     },
   }
   ```

3. **Page.** Read it with `useQuery`, and write with `useMutation` that invalidates on success. The shape to copy is
   `features/settings/pages/ApprovalsPage.vue`:

   ```ts
   const queryClient = useQueryClient()
   const providers = useQuery({ queryKey: keys.providers.list(), queryFn: listProviders })
   const remove = useMutation({
     mutationFn: removeProvider,
     onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.providers.root() }),
   })
   ```

   In the template, show the skeleton while `providers.isPending.value`, and show the data only when
   `providers.data.value` exists. A failed first load has no data, and must show its error, not an empty state.
   Show an error from `remove.error.value` or `providers.error.value` in its own line, above the skeleton / data
   chain and outside it, so it can never hide the content next to it (when a refetch fails, the stale data stays and
   this line says why). Use an `ApiError`'s message when there is one. `ApprovalsPage.vue` and
   `StandingApprovalsPage.vue` both do it this way.

4. **Test.** Mount the page with a fresh client so no answer is cached from another test:

   ```ts
   import { queryPlugin, testQueryClient } from './helpers'
   mount(Page, { global: { plugins: [pinia, queryPlugin(testQueryClient())] } })
   ```

   `testQueryClient()` is the app's client without retries, so a failing request fails at once. A test that needs to
   change the server's answer between two loads changes the stubbed route (`stubApi` reads it at call time).

## Wire a hub event to a query

When the server pushes an event that only means "this changed", add one line to `invalidatedBy` in
`hubInvalidation.ts`, with the event name as the server sends it and the key it makes stale:

```ts
export const invalidatedBy: Record<string, () => QueryKey> = {
  standingApprovalTakenBack: () => keys.standingApprovals.mine(),
  providerChanged: () => keys.providers.root(), // the new line
}
```

The hub registers a handler for each event in that table, and refetches only the queries a page is showing. After
any reconnect it makes every query stale, because events sent while the connection was down are lost.

**Where the hub connects.** The chat store (`features/chat/store.ts`) connects the hub as soon as a person is signed
in, from a watcher on `session.me?.personId`, whether or not a thread is open. So a page opened directly (a reload, a
bookmark) receives these events too. Opening a thread still joins that thread on the same connection. Nothing for a
new page needs wiring: a page only needs its query to be one the event invalidates.

Test the event the way `tests/liveSettings.spec.ts` does: it mocks only the SignalR socket (with
`fakeHubConnection()` from `tests/helpers.ts`), sets a signed-in session, mounts the page without opening any thread,
changes the stubbed route, calls `connection.push('theEvent')`, and checks the page. Add the control as well: with no
event the page does not change, and signed out there is no connection.

## Things to know

- Every change of who is signed in clears the whole cache, so the next person never sees the last one's answers.
  `features/auth/store.ts` does this from a watcher on `me.personId` (a sign-out, or a second person signing in on the
  same tab), and `signOut()` also clears before it sends its request so nothing refetches on the ending session. Do
  not cache an answer anywhere else (a Pinia store, a module variable) that would outlive the person it belongs to.
- Changing the cache directly (`setQueryData`) is for tests. In the app, change the server and invalidate.
