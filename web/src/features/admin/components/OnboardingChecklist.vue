<script setup lang="ts">
import { CheckCircle2, Circle, Radar, X } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import { toast } from 'vue-sonner'
import { dismissAdminOnboarding, getAdminOnboarding, type OnboardingChecklistView } from '@/features/admin/api'
import { useSession } from '@/features/auth/store'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'

const session = useSession()
const queryClient = useQueryClient()

const isAdmin = computed(() => session.me?.role === 'Admin')

const onboardingQuery = useQuery({
  queryKey: keys.adminOrg.onboarding(),
  queryFn: getAdminOnboarding,
  enabled: isAdmin,
})

const steps = computed(() => {
  const data = onboardingQuery.data.value
  if (!data) return []
  return [
    {
      key: 'org-name',
      label: 'Name your workspace',
      done: data.hasNonDefaultOrgName,
      to: '/admin/org?tab=general',
      optional: false,
    },
    {
      key: 'provider',
      label: 'Connect an AI provider',
      done: data.hasProvider,
      to: '/admin/agents?tab=providers',
      optional: false,
    },
    {
      key: 'agent',
      label: 'Create an agent',
      done: data.hasAgent,
      to: '/admin/agents',
      optional: false,
    },
    {
      key: 'invite',
      label: 'Invite someone',
      done: data.hasInvitedSomeone,
      to: '/admin/people',
      optional: false,
    },
    {
      key: 'system-email',
      label: 'Optional: Configure system email',
      done: data.hasSystemEmail,
      to: '/admin/org?tab=system-email',
      optional: true,
    },
    {
      key: 'workspace-network',
      label: 'Optional: Review workspace network allow-list',
      done: Boolean(data.hasReviewedWorkspaceNetwork),
      to: '/admin/sandbox',
      optional: true,
    },
  ]
})

const coreSteps = computed(() => steps.value.filter((s) => !s.optional))
const completedCoreCount = computed(() => coreSteps.value.filter((s) => s.done).length)
const allCoreDone = computed(() => coreSteps.value.length > 0 && completedCoreCount.value === coreSteps.value.length)

const visible = computed(() => {
  const data = onboardingQuery.data.value
  return isAdmin.value && Boolean(data) && !data!.dismissed && !allCoreDone.value
})

const dismissMutation = useMutation({
  mutationFn: dismissAdminOnboarding,
  onSuccess: async () => {
    queryClient.setQueryData<OnboardingChecklistView | undefined>(keys.adminOrg.onboarding(), (old) =>
      old ? { ...old, dismissed: true } : old,
    )
    await queryClient.invalidateQueries({ queryKey: keys.adminOrg.onboarding() })
  },
  onError: (e) => {
    toast.error(e instanceof Error ? e.message : 'Could not dismiss checklist.')
  },
})
</script>

<template>
  <Card v-if="visible" data-onboarding-checklist class="w-full max-w-lg text-left shadow-soft">
    <CardHeader class="flex flex-row items-start justify-between gap-3 space-y-0">
      <div class="flex flex-col gap-1">
        <CardTitle class="font-serif text-lg">Get your workspace ready</CardTitle>
        <CardDescription data-onboarding-progress>
          {{ completedCoreCount }} of {{ coreSteps.length }} core steps complete
        </CardDescription>
      </div>
      <Button
        type="button"
        variant="ghost"
        size="sm"
        class="min-h-9 shrink-0 gap-1.5 text-muted-foreground"
        data-dismiss-onboarding
        :disabled="dismissMutation.isPending.value"
        @click="dismissMutation.mutate()"
      >
        <X class="size-4" />
        <span>Dismiss</span>
      </Button>
    </CardHeader>
    <CardContent>
      <ul class="flex flex-col gap-2">
        <li v-for="step in steps" :key="step.key">
          <RouterLink
            :to="step.to"
            :data-onboarding-step="step.key"
            class="flex min-h-11 items-center gap-3 rounded-xl border border-border/70 px-3.5 py-2.5 text-sm transition-colors hover:bg-muted/50"
          >
            <CheckCircle2 v-if="step.done" class="size-4 shrink-0 text-status-success" aria-hidden="true" />
            <Circle v-else class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
            <span :class="step.done ? 'text-muted-foreground line-through' : 'font-medium text-foreground'">
              {{ step.label }}
            </span>
          </RouterLink>
          <div
            v-if="step.key === 'provider' && !step.done"
            class="mt-1.5 flex flex-wrap items-center justify-between gap-2 rounded-xl border border-border/60 bg-muted/30 px-3.5 py-2 text-xs text-muted-foreground"
          >
            <span class="inline-flex items-center gap-1.5">
              <Radar class="size-3.5 shrink-0 text-primary" aria-hidden="true" />
              <span>Running Ollama or LM Studio locally?</span>
            </span>
            <RouterLink
              to="/admin/agents?tab=providers&discover=local"
              data-onboarding-detect-local
              class="inline-flex min-h-8 items-center font-medium text-primary underline underline-offset-2 pointer-coarse:min-h-10"
            >
              Detect local models
            </RouterLink>
          </div>
        </li>
      </ul>
    </CardContent>
  </Card>
</template>
