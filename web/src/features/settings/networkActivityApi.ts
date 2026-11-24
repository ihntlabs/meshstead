import { api } from '@/shared/api/client'

/**
 * What one command's connections to one host and port did. `host` is the name, or "(a name carrying a key)" for a name that carried a
 * key (the server writes it; never render anything else for that row). `refused` is the refusal's own sentence from the server (the
 * same one the model's Network line has), null for an allowed connection; `cut` the note of a connection cut while it was relayed.
 */
export type NetworkActivityRow = {
  host: string
  port: number
  count: number
  up: number
  down: number
  refused: string | null
  cut: string | null
}

/**
 * One command's credentialed Git use: the provider kind, the account login, the owner/repository (empty when the request named none),
 * the operation in the page's own words, and how many brokered requests carried it. An entry is the broker's attempt - never that Git accepted a ref or a push completed. At most 32
 * unique entries per command are kept; the ones left out are counted in `moreGitUses`.
 */
export type NetworkActivityGitUse = {
  kind: string
  account: string
  repository: string
  operation: string
  requests: number
}

/**
 * One command window. Ids only: the page names the room from the rooms it already holds ("A room" when it is not there) and opens the
 * chat from `roomId` and `threadId`; the answer carries no title and no room name. `private` is true when the command ran in the
 * person's own workspace. `more` rows were left out after those shown, and `moreUp` / `moreDown` are their bytes. `gitUses` are the
 * command's credentialed Git attempts, kept under the same visibility as the block itself; `moreGitUses` counts the unique entries
 * the window left out after those.
 */
export type NetworkActivityBlock = {
  id: string
  closedAt: string
  /** The agent's id; the page shows its name. */
  agent: string
  private: boolean
  roomId: string
  threadId: string
  refused: number
  rows: NetworkActivityRow[]
  more: number
  moreUp: number
  moreDown: number
  gitUses: NetworkActivityGitUse[]
  moreGitUses: number
}

/** The blocks the person may read, newest first. `capped`: more exist beyond these, so the page says "Showing the newest 200." */
export type NetworkActivity = { blocks: NetworkActivityBlock[]; capped: boolean }

export const listNetworkActivity = () => api<NetworkActivity>('/api/network-activity')
