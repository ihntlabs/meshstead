const ACP_PRESET_LABELS: Record<string, string> = {
  'claude-code': 'Claude Code',
  hermes: 'Hermes',
  codex: 'Codex',
  'gemini-cli': 'Gemini CLI',
  opencode: 'OpenCode',
  copilot: 'Copilot',
  custom: 'Custom',
}

export function formatAcpPresetLabel(preset: string | null | undefined): string {
  const key = (preset ?? '').trim().toLowerCase()
  if (!key) return 'Custom'
  return ACP_PRESET_LABELS[key] ?? preset!.trim()
}
