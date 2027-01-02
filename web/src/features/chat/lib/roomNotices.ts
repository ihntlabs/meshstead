import type { RoomNotice } from '../types'

/** What a notice says, in the design's words; null for a kind the design gives no line (the list does not show it). */
export function noticeText(n: RoomNotice): string | null {
  switch (n.kind) {
    case 'OwnerChanged':
      return `${n.subjectName ?? 'Someone'} is now room owner`
    case 'Archived':
      return `${n.actorName} archived this room`
    case 'Restored':
      return `${n.actorName} restored this room`
    case 'AdminJoined':
      return `${n.actorName} joined as room owner`
    case 'MachineReset':
      return `${n.actorName} reset the workspace`
    case 'RetentionChanged':
      if (n.retentionDays && n.retentionDays > 0) {
        return `${n.actorName} set chat retention to ${n.retentionDays} ${n.retentionDays === 1 ? 'day' : 'days'}`
      }
      if (n.retentionDays === 0) return `${n.actorName} turned off chat retention`
      return `${n.actorName} updated chat retention`
    default:
      return null
  }
}
