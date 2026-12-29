<script setup lang="ts">
import { useMutation } from '@tanstack/vue-query'
import { Download } from '@lucide/vue'
import { shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Spinner } from '@/shared/ui/spinner'
import { downloadMyData } from '../profileApi'

const errorMessage = shallowRef<string | null>(null)

const exportMutation = useMutation({
  mutationFn: downloadMyData,
  onMutate: () => {
    errorMessage.value = null
  },
  onSuccess: ({ blob, filename }) => {
    const objectUrl = URL.createObjectURL(blob)
    try {
      const link = document.createElement('a')
      link.href = objectUrl
      link.download = filename
      link.rel = 'noopener'
      link.style.display = 'none'
      document.body.appendChild(link)
      link.click()
      link.remove()
    } finally {
      window.setTimeout(() => URL.revokeObjectURL(objectUrl), 10_000)
    }
    toast.success('Your data export is downloading.')
  },
  onError: (err) => {
    errorMessage.value =
      err instanceof ApiError
        ? err.message
        : err instanceof Error && err.message
          ? err.message
          : 'Could not prepare your data export. Please try again.'
  },
})

function startDownload() {
  if (exportMutation.isPending.value) return
  exportMutation.mutate()
}
</script>

<template>
  <Card data-download-my-data-card>
    <CardHeader>
      <CardTitle>Your data</CardTitle>
      <CardDescription>
        Download a personal ZIP archive containing your profile, private and direct chat transcripts and files, your own messages in shared rooms, memories, personal lists, private skills, scheduled jobs, personal apps, personal knowledge, personal boards, and account metadata.
      </CardDescription>
    </CardHeader>
    <CardContent class="flex flex-col gap-4">
      <p class="rounded-xl border bg-muted/40 px-3.5 py-2.5 text-sm text-muted-foreground">
        For your security and coworkers' privacy, passwords, passkeys, API keys, OAuth tokens, Vault secrets, SSH private keys, off-the-record messages, other people's shared-room messages, and per-app SQLite databases are never included in this archive.
      </p>

      <p
        v-if="errorMessage"
        data-download-my-data-error
        role="alert"
        class="rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm font-medium text-destructive"
      >
        {{ errorMessage }}
      </p>

      <div>
        <Button
          type="button"
          variant="outline"
          data-download-my-data
          class="min-h-11 sm:min-h-9"
          :disabled="exportMutation.isPending.value"
          @click="startDownload"
        >
          <Spinner v-if="exportMutation.isPending.value" data-icon="inline-start" />
          <Download v-else class="size-4" data-icon="inline-start" aria-hidden="true" />
          {{ exportMutation.isPending.value ? 'Preparing download…' : 'Download my data' }}
        </Button>
      </div>
    </CardContent>
  </Card>
</template>
