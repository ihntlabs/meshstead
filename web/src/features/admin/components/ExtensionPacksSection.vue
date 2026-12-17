<script setup lang="ts">
import { Package, Plus, Trash2, Upload } from '@lucide/vue'
import { computed, useId } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Label } from '@/shared/ui/label'
import { Skeleton } from '@/shared/ui/skeleton'
import { useExtensionPacks } from '../composables/useExtensionPacks'
import ExtensionPackInstallDialog from './ExtensionPackInstallDialog.vue'

const ext = useExtensionPacks()
const headingId = useId()
const removeSkillsId = useId()

const confirmOpen = computed({
  get: () => ext.confirmRemove.value !== null,
  set: (v: boolean) => {
    if (!v) ext.confirmRemove.value = null
  },
})

const confirmDescription = computed(() =>
  ext.confirmRemove.value
    ? `Remove "${ext.confirmRemove.value.name}" and its owned MCP server configuration(s) (${ext.confirmRemove.value.mcpServerSlugs.join(', ') || 'none'})?`
    : '',
)
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-3">
    <div class="flex flex-wrap items-start justify-between gap-3">
      <div class="max-w-2xl">
        <h2 :id="headingId" class="text-base font-semibold">Extension packs</h2>
        <p class="text-sm text-muted-foreground">
          Install portable <code class="font-mono text-foreground">MCP + SKILL.md + mcp-app</code> bundles from starter presets, <code class="font-mono text-foreground">.zip</code> archives, or JSON manifests. Everything runs strictly out-of-process.
        </p>
      </div>
      <div class="flex flex-wrap items-center gap-2">
        <Button type="button" variant="outline" class="min-h-9 pointer-coarse:min-h-11" data-ext-open-zip @click="ext.openInstall('zip')">
          <Upload class="size-4" />
          Upload .zip
        </Button>
        <Button type="button" class="min-h-9 pointer-coarse:min-h-11" data-ext-open-install @click="ext.openInstall('catalog')">
          <Plus class="size-4" />
          Install pack
        </Button>
      </div>
    </div>

    <p v-if="ext.packsLoadError.value" role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-medium text-destructive">
      {{ ext.packsLoadError.value }}
    </p>

    <Skeleton v-else-if="ext.packsPending.value" class="h-28 rounded-2xl" />

    <Empty v-else-if="ext.packs.value.length === 0" data-extension-packs-empty class="rounded-2xl border border-solid bg-card py-10 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-10 rounded-xl bg-secondary text-secondary-foreground"><Package class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-base font-semibold text-foreground">No extension packs installed</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">
          Add curated starter packs like Linear, Notion, Playwright, or Context7, or upload a Portable Agent Plugin <code class="font-mono">.zip</code>.
        </EmptyDescription>
      </EmptyHeader>
    </Empty>

    <div v-else class="grid gap-3 md:grid-cols-2">
      <Card v-for="pack in ext.packs.value" :key="pack.slug" :data-extension-pack="pack.slug" class="shadow-soft">
        <CardHeader class="flex flex-row items-start justify-between gap-3 space-y-0 pb-3">
          <div class="min-w-0">
            <div class="flex flex-wrap items-center gap-2">
              <CardTitle class="text-base">{{ pack.name }}</CardTitle>
              <Badge variant="outline">v{{ pack.version }}</Badge>
              <Badge v-if="pack.category" variant="outline">{{ pack.category }}</Badge>
              <Badge :variant="pack.enabled ? 'secondary' : 'outline'" :data-extension-pack-status="pack.slug">
                {{ pack.enabled ? 'Enabled' : 'Disabled' }}
              </Badge>
            </div>
            <CardDescription class="mt-1">{{ pack.description }}</CardDescription>
          </div>
          <div class="flex shrink-0 items-center gap-1.5">
            <Button
              type="button"
              size="sm"
              class="min-h-9 pointer-coarse:min-h-11"
              :variant="pack.enabled ? 'outline' : 'default'"
              :disabled="ext.isToggling.value"
              :data-extension-pack-toggle="pack.slug"
              @click="ext.runToggle({ slug: pack.slug, enabled: !pack.enabled })"
            >
              {{ pack.enabled ? 'Disable' : 'Enable' }}
            </Button>
            <Button
              type="button"
              size="sm"
              variant="ghost"
              class="min-h-9 text-destructive hover:text-destructive pointer-coarse:min-h-11"
              :aria-label="`Remove ${pack.name}`"
              :data-extension-pack-remove="pack.slug"
              @click="ext.confirmRemove.value = pack; ext.removeSkillsOnDelete.value = true"
            >
              <Trash2 class="size-4" />
            </Button>
          </div>
        </CardHeader>
        <CardContent class="flex flex-wrap gap-1.5 pt-0">
          <Badge v-if="pack.mcpServerSlugs.length" variant="secondary">
            {{ pack.mcpServerSlugs.length }} MCP · {{ pack.toolCount }} tools
          </Badge>
          <Badge v-if="pack.mcpAppCount > 0" variant="secondary">
            {{ pack.mcpAppCount }} mcp-app
          </Badge>
          <Badge v-if="pack.skillNames.length" variant="outline">
            {{ pack.skillNames.length }} skill{{ pack.skillNames.length === 1 ? '' : 's' }}
          </Badge>
          <Badge v-if="pack.capabilities.hasStdioCommands" variant="outline">Sandboxed stdio</Badge>
          <Badge v-if="pack.capabilities.hasSkillScripts" variant="outline">Includes scripts</Badge>
          <Badge v-for="host in pack.capabilities.networkHosts" :key="host" variant="outline">{{ host }}</Badge>
        </CardContent>
      </Card>
    </div>

    <ExtensionPackInstallDialog
      v-model:open="ext.installOpen.value"
      v-model:source-mode="ext.sourceMode.value"
      v-model:selected-file="ext.selectedFile.value"
      v-model:manifest-json="ext.manifestJson.value"
      :catalog="ext.catalog.value"
      :catalog-pending="ext.catalogPending.value"
      :preview="ext.preview.value"
      :previewing="ext.isPreviewing.value"
      :installing="ext.isInstalling.value"
      :error="ext.actionError.value"
      @preview="(payload) => ext.runPreview(payload)"
      @install="(payload) => ext.runInstall(payload)"
      @reset-preview="ext.preview.value = null; ext.actionError.value = null"
    />

    <ConfirmDialog
      :open="confirmOpen"
      title="Remove extension pack?"
      :description="confirmDescription"
      confirm-label="Remove pack"
      confirming-label="Removing…"
      confirm-test-id="confirm-remove-extension-pack"
      :busy="ext.isRemoving.value"
      @update:open="(val) => { if (!val) ext.confirmRemove.value = null }"
      @confirm="ext.confirmRemove.value && ext.runRemove({ slug: ext.confirmRemove.value.slug, removeSkills: ext.removeSkillsOnDelete.value })"
    >
      <div v-if="ext.confirmRemove.value?.skillIds.length" class="flex items-center gap-2 pt-2">
        <Checkbox :id="removeSkillsId" v-model="ext.removeSkillsOnDelete.value" />
        <Label :for="removeSkillsId" class="text-sm font-normal">
          Also remove {{ ext.confirmRemove.value.skillIds.length }} bundled library skill(s)
        </Label>
      </div>
    </ConfirmDialog>
  </section>
</template>
