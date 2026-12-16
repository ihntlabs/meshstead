<script setup lang="ts">
import { ArrowLeftRight } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed, ref, useId, watch } from 'vue'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { getSkillVersion } from '../skillsApi'

type DiffLine = {
  kind: 'same' | 'add' | 'del'
  oldLine: number | null
  newLine: number | null
  text: string
}

type FileDiffEntry = {
  path: string
  status: 'added' | 'removed' | 'modified' | 'unchanged'
  lines: DiffLine[]
}

const props = defineProps<{
  skillId: string
  versions: number[]
  initialBase: number
  initialCompare: number
}>()

const idPrefix = useId()
const baseVersion = ref(props.initialBase)
const compareVersion = ref(props.initialCompare)

const baseVersionModel = computed({
  get: () => String(baseVersion.value),
  set: (v: string) => {
    const parsed = Number(v)
    if (Number.isFinite(parsed) && parsed > 0) baseVersion.value = parsed
  },
})

const compareVersionModel = computed({
  get: () => String(compareVersion.value),
  set: (v: string) => {
    const parsed = Number(v)
    if (Number.isFinite(parsed) && parsed > 0) compareVersion.value = parsed
  },
})

watch(
  () => [props.skillId, props.initialBase, props.initialCompare] as const,
  ([, b, c]) => {
    baseVersion.value = b
    compareVersion.value = c
  },
)

const baseQuery = useQuery({
  queryKey: computed(() => keys.skills.version(props.skillId, baseVersion.value)),
  queryFn: () => getSkillVersion(props.skillId, baseVersion.value),
  enabled: computed(() => !!props.skillId && baseVersion.value > 0),
})

const compareQuery = useQuery({
  queryKey: computed(() => keys.skills.version(props.skillId, compareVersion.value)),
  queryFn: () => getSkillVersion(props.skillId, compareVersion.value),
  enabled: computed(() => !!props.skillId && compareVersion.value > 0),
})

function swapVersions() {
  const prevBase = baseVersion.value
  baseVersion.value = compareVersion.value
  compareVersion.value = prevBase
}

function splitLines(text: string): string[] {
  if (!text) return []
  return text.replace(/\r\n/g, '\n').split('\n')
}

function computeLineDiff(before: string, after: string): DiffLine[] {
  const a = splitLines(before)
  const b = splitLines(after)
  const m = a.length
  const n = b.length

  if (m === 0 && n === 0) return []
  if (m === 0) return b.map((text, idx) => ({ kind: 'add', oldLine: null, newLine: idx + 1, text }))
  if (n === 0) return a.map((text, idx) => ({ kind: 'del', oldLine: idx + 1, newLine: null, text }))

  // Trim common prefix and suffix to keep DP small and fast.
  let prefix = 0
  while (prefix < m && prefix < n && a[prefix] === b[prefix]) prefix++

  let suffix = 0
  while (suffix < m - prefix && suffix < n - prefix && a[m - 1 - suffix] === b[n - 1 - suffix]) suffix++

  const result: DiffLine[] = []
  for (let i = 0; i < prefix; i++) {
    result.push({ kind: 'same', oldLine: i + 1, newLine: i + 1, text: a[i]! })
  }

  const midA = a.slice(prefix, m - suffix)
  const midB = b.slice(prefix, n - suffix)
  const mm = midA.length
  const nn = midB.length

  if (mm === 0) {
    for (let j = 0; j < nn; j++) {
      result.push({ kind: 'add', oldLine: null, newLine: prefix + j + 1, text: midB[j]! })
    }
  } else if (nn === 0) {
    for (let i = 0; i < mm; i++) {
      result.push({ kind: 'del', oldLine: prefix + i + 1, newLine: null, text: midA[i]! })
    }
  } else if (mm * nn <= 200_000) {
    const stride = nn + 1
    const dp = new Int32Array((mm + 1) * stride)
    for (let i = mm - 1; i >= 0; i--) {
      for (let j = nn - 1; j >= 0; j--) {
        if (midA[i] === midB[j]) {
          dp[i * stride + j] = dp[(i + 1) * stride + (j + 1)]! + 1
        } else {
          const down = dp[(i + 1) * stride + j]!
          const right = dp[i * stride + (j + 1)]!
          dp[i * stride + j] = down >= right ? down : right
        }
      }
    }

    let i = 0
    let j = 0
    while (i < mm && j < nn) {
      if (midA[i] === midB[j]) {
        result.push({ kind: 'same', oldLine: prefix + i + 1, newLine: prefix + j + 1, text: midA[i]! })
        i++
        j++
      } else if (dp[(i + 1) * stride + j]! >= dp[i * stride + (j + 1)]!) {
        result.push({ kind: 'del', oldLine: prefix + i + 1, newLine: null, text: midA[i]! })
        i++
      } else {
        result.push({ kind: 'add', oldLine: null, newLine: prefix + j + 1, text: midB[j]! })
        j++
      }
    }
    while (i < mm) {
      result.push({ kind: 'del', oldLine: prefix + i + 1, newLine: null, text: midA[i]! })
      i++
    }
    while (j < nn) {
      result.push({ kind: 'add', oldLine: null, newLine: prefix + j + 1, text: midB[j]! })
      j++
    }
  } else {
    for (let i = 0; i < mm; i++) {
      result.push({ kind: 'del', oldLine: prefix + i + 1, newLine: null, text: midA[i]! })
    }
    for (let j = 0; j < nn; j++) {
      result.push({ kind: 'add', oldLine: null, newLine: prefix + j + 1, text: midB[j]! })
    }
  }

  for (let k = 0; k < suffix; k++) {
    const oldIdx = m - suffix + k
    const newIdx = n - suffix + k
    result.push({ kind: 'same', oldLine: oldIdx + 1, newLine: newIdx + 1, text: a[oldIdx]! })
  }

  return result
}

const baseDoc = computed(() => baseQuery.data.value)
const compareDoc = computed(() => compareQuery.data.value)
const loading = computed(() => baseQuery.isLoading.value || compareQuery.isLoading.value)
const error = computed(() => {
  const e = baseQuery.error.value ?? compareQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Could not load skill versions.'
})

const descriptionChanged = computed(() =>
  baseDoc.value !== undefined && compareDoc.value !== undefined && baseDoc.value.description !== compareDoc.value.description,
)

const bodyDiff = computed(() => {
  if (!baseDoc.value || !compareDoc.value) return []
  return computeLineDiff(baseDoc.value.body, compareDoc.value.body)
})

const bodyChanged = computed(() => bodyDiff.value.some((l) => l.kind !== 'same'))

const fileDiffs = computed<FileDiffEntry[]>(() => {
  if (!baseDoc.value || !compareDoc.value) return []
  const baseMap = new Map(baseDoc.value.files.map((f) => [f.path, f.text]))
  const compareMap = new Map(compareDoc.value.files.map((f) => [f.path, f.text]))
  const paths = [...new Set([...baseMap.keys(), ...compareMap.keys()])].sort()
  return paths.map((path) => {
    const before = baseMap.get(path)
    const after = compareMap.get(path)
    if (before === undefined) {
      return { path, status: 'added', lines: computeLineDiff('', after ?? '') }
    }
    if (after === undefined) {
      return { path, status: 'removed', lines: computeLineDiff(before, '') }
    }
    if (before === after) {
      return { path, status: 'unchanged', lines: [] }
    }
    return { path, status: 'modified', lines: computeLineDiff(before, after) }
  })
})

const lineClass = (kind: DiffLine['kind']) => {
  if (kind === 'add') return 'bg-status-success/15 text-status-success'
  if (kind === 'del') return 'bg-destructive/15 text-destructive'
  return 'text-foreground'
}

const linePrefix = (kind: DiffLine['kind']) => (kind === 'add' ? '+' : kind === 'del' ? '-' : ' ')
</script>

<template>
  <div data-version-diff class="flex min-w-0 flex-col gap-4">
    <div class="flex flex-wrap items-end gap-2 rounded-xl border bg-muted/20 p-3">
      <div class="flex min-w-[7rem] flex-1 flex-col gap-1">
        <Label :for="`${idPrefix}-base`" class="text-xs font-semibold text-muted-foreground">Base</Label>
        <Select v-model="baseVersionModel">
          <SelectTrigger :id="`${idPrefix}-base`" data-diff-base class="h-9 w-full">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectItem v-for="v in versions" :key="v" :value="String(v)">v{{ v }}</SelectItem>
          </SelectContent>
        </Select>
      </div>

      <Button
        type="button"
        variant="outline"
        size="sm"
        class="min-h-9 shrink-0 pointer-coarse:min-h-11"
        aria-label="Swap base and compare versions"
        @click="swapVersions"
      >
        <ArrowLeftRight class="size-4" />
      </Button>

      <div class="flex min-w-[7rem] flex-1 flex-col gap-1">
        <Label :for="`${idPrefix}-compare`" class="text-xs font-semibold text-muted-foreground">Compare</Label>
        <Select v-model="compareVersionModel">
          <SelectTrigger :id="`${idPrefix}-compare`" data-diff-compare class="h-9 w-full">
            <SelectValue />
          </SelectTrigger>
          <SelectContent>
            <SelectItem v-for="v in versions" :key="v" :value="String(v)">v{{ v }}</SelectItem>
          </SelectContent>
        </Select>
      </div>
    </div>

    <div v-if="loading" class="flex flex-col gap-2 rounded-xl border bg-card p-3" aria-busy="true" aria-label="Loading diff">
      <Skeleton class="h-4 w-3/4" />
      <Skeleton class="h-4 w-full" />
      <Skeleton class="h-4 w-5/6" />
    </div>

    <p v-else-if="error" role="alert" class="text-sm font-semibold text-destructive">{{ error }}</p>

    <template v-else-if="baseDoc && compareDoc">
      <!-- Description diff -->
      <section class="flex flex-col gap-1.5" data-diff-description>
        <div class="flex items-center gap-2">
          <h3 class="text-sm font-semibold text-foreground">Description</h3>
          <Badge v-if="!descriptionChanged" variant="secondary" class="text-[11px]">Unchanged</Badge>
        </div>
        <div v-if="descriptionChanged" class="overflow-x-auto rounded-xl border font-mono text-xs">
          <div class="bg-destructive/15 px-3 py-1.5 break-words text-destructive">- {{ baseDoc.description }}</div>
          <div class="bg-status-success/15 px-3 py-1.5 break-words text-status-success">+ {{ compareDoc.description }}</div>
        </div>
        <p v-else class="text-sm text-muted-foreground">{{ compareDoc.description }}</p>
      </section>

      <!-- Instructions diff -->
      <section class="flex flex-col gap-1.5" data-diff-body>
        <div class="flex items-center gap-2">
          <h3 class="text-sm font-semibold text-foreground">Instructions</h3>
          <Badge v-if="!bodyChanged" variant="secondary" class="text-[11px]">Unchanged</Badge>
        </div>
        <div class="max-h-72 overflow-auto rounded-xl border bg-card font-mono text-xs">
          <div
            v-for="(line, idx) in bodyDiff"
            :key="idx"
            class="flex gap-2 px-3 py-0.5 whitespace-pre-wrap break-words"
            :class="lineClass(line.kind)"
          >
            <span class="w-4 shrink-0 select-none text-right opacity-70">{{ linePrefix(line.kind) }}</span>
            <span class="min-w-0 flex-1">{{ line.text || ' ' }}</span>
          </div>
        </div>
      </section>

      <!-- Files diff -->
      <section v-if="fileDiffs.length > 0" class="flex flex-col gap-2" data-diff-files>
        <h3 class="text-sm font-semibold text-foreground">Files</h3>
        <div v-for="file in fileDiffs" :key="file.path" class="rounded-xl border bg-card">
          <div class="flex items-center justify-between gap-2 border-b px-3 py-2 text-xs">
            <span class="min-w-0 truncate font-mono font-medium text-foreground">{{ file.path }}</span>
            <Badge
              :variant="file.status === 'removed' ? 'destructive' : file.status === 'unchanged' ? 'secondary' : 'outline'"
              class="shrink-0 capitalize"
            >
              {{ file.status }}
            </Badge>
          </div>
          <div v-if="file.lines.length > 0" class="max-h-48 overflow-auto font-mono text-xs">
            <div
              v-for="(line, idx) in file.lines"
              :key="idx"
              class="flex gap-2 px-3 py-0.5 whitespace-pre-wrap break-words"
              :class="lineClass(line.kind)"
            >
              <span class="w-4 shrink-0 select-none text-right opacity-70">{{ linePrefix(line.kind) }}</span>
              <span class="min-w-0 flex-1">{{ line.text || ' ' }}</span>
            </div>
          </div>
        </div>
      </section>
    </template>
  </div>
</template>
