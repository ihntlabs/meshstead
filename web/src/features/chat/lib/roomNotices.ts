import type { RoomNotice } from '../types'

/** What a notice says, in the design's words; null for a kind the design gives no line (the list does not show it). */
export function noticeText(n: RoomNotice): string | null {
  switch (n.kind) {
    case 'OwnerChanged':
      return `${n.subjectName ?? 'Someone'} now looks after this room`
    case 'Archived':
      return `${n.actorName} archived this room`
    case 'Restored':
      return `${n.actorName} restored this room`
    case 'AdminJoined':
      return `${n.actorName} joined to look after this room`
    case 'MachineReset':
      return `${n.actorName} reset this room's computer`
    default:
      return null
  }
}
