/**
 * The words the screen uses for Meshstead's own things, in one place.
 *
 * Code names are not copy: the code says Organization (OrgId) and RoomKind 'Shared', but a household and a
 * workplace call those different things. A skin overrides these; nothing else on screen should spell them out. Where
 * the org's own name reads naturally (the account menu's "Admin in <name>"), use the name and fall back to these.
 */
export const nouns = {
  /** The top level: everyone on this install. */
  org: 'organization',
  orgPlural: 'organizations',
  /** A room several people and agents share (RoomKind 'Shared'). */
  sharedRoom: 'shared room',
  sharedRooms: 'shared rooms',
} as const

export type Nouns = typeof nouns

/** A noun at the start of a heading or label: "shared rooms" -> "Shared rooms". */
export const sentenceCase = (word: string) => word.charAt(0).toUpperCase() + word.slice(1)
