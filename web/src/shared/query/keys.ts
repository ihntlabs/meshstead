/**
 * Every query key in the app lives here, as a function, so a key is written once and a rename is one edit.
 *
 * Keys are arrays that go from general to specific, because invalidating a key also invalidates every key that starts
 * with it. Add one group per kind of thing the server owns, with a `root()` for the whole group and one function per
 * query inside it. Anything the query needs to tell one answer from another (an id, a filter) is an argument.
 */
export const keys = {
  standingApprovals: {
    /** Every standing-approval query, a person's and an admin's alike. Invalidate this when a rule changes. */
    root: () => ['standing-approvals'] as const,
    /** The signed-in person's own rules: the ones in force, and the ones an admin took back. */
    mine: () => ['standing-approvals', 'mine'] as const,
    /** Everyone's rules, for admins. */
    all: () => ['standing-approvals', 'all'] as const,
  },
}
