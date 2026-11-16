<script setup lang="ts">
import { Clock, ShieldCheck } from '@lucide/vue'
import { computed } from 'vue'
import type { Approval } from '../types'
import { prettyArguments, skillArguments } from '../lib/approvalArguments'
import { Alert } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'

const props = defineProps<{ approval: Approval; agentName: string; busy?: boolean }>()
defineEmits<{ approve: []; approveTurn: []; approveAlways: []; deny: []; sendAway: [] }>()

/** Every card's arguments, as pretty JSON with invisible and reordering characters written out. */
const pretty = computed(() => prettyArguments(props.approval.arguments))

/**
 * A skill save's card (skills plan, Ruling 32): the steps, a file's content, a patch's find and replace and a note are what a
 * person must read before they approve, so each is shown as text with its size, its lines kept, instead of one JSON string.
 */
const skill = computed(() => (props.approval.tool === 'skill_manage' ? skillArguments(props.approval.arguments) : null))

/** What "Always allow" sets up, in the server's words when it sent them; never an empty "Always allow: ." */
const alwaysLine = computed(() =>
  props.approval.standingLabel
    ? `Always allow: ${props.approval.standingLabel}. You can take this back in Settings.`
    : `Always allow lets ${props.agentName} do this again without asking. You can take this back in Settings.`,
)

/**
 * "Allow for this reply" covers every later call its key matches, not only the one shown, so it is offered only with the
 * server's words for that reach. A card from before those words existed offers once and deny.
 */
const turnOffered = computed(() => props.approval.canApprove && props.approval.canAllowTurn && !!props.approval.turnLabel)
const turnLine = computed(() => `Allow for this reply: ${props.approval.turnLabel}.`)

const waiting = computed(() =>
  props.approval.target === 'person'
    ? `Only ${props.approval.ownerName} can approve this.`
    : `Waiting for ${props.approval.ownerName} or an admin to decide.`,
)
</script>

<template>
  <!-- A decision, not an alarm: lavender, set apart from the conversation, with the details in plain view. -->
  <Alert class="approval flex flex-col gap-3 rounded-2xl border-notice-border bg-notice p-4 text-notice-foreground shadow-soft sm:p-5">
    <div class="flex items-start gap-3">
      <span class="approval-mark grid size-10 shrink-0 place-items-center rounded-xl bg-notice-strong/15 text-notice-strong" aria-hidden="true">
        <ShieldCheck class="size-5" />
      </span>
      <div class="flex min-w-0 flex-col gap-1 pt-0.5">
        <p class="text-[1.0625rem] leading-snug font-semibold break-words">
          {{ agentName }} wants to use <code class="rounded-md bg-notice-strong/12 px-1.5 py-0.5 font-mono text-[0.88em] break-all">{{ approval.tool }}</code>
        </p>
        <!-- The reason can hold a whole command or file after its dangers: every line of it stays a line. -->
        <p data-reason class="text-[0.9375rem] leading-relaxed whitespace-pre-wrap break-words text-notice-foreground/85">{{ approval.reason }}</p>
      </div>
    </div>
    <template v-if="skill">
      <pre v-if="skill.rest" data-arguments class="max-h-48 overflow-auto rounded-xl border border-notice-border/70 bg-card/80 px-3.5 py-3 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words text-card-foreground">{{ skill.rest }}</pre>
      <section v-for="t in skill.texts" :key="t.field" :data-skill-text="t.field" class="flex flex-col gap-1">
        <p data-size class="text-sm font-medium break-words text-notice-foreground/85">{{ t.label }} · {{ t.size }}</p>
        <pre class="max-h-80 overflow-auto rounded-xl border border-notice-border/70 bg-card/80 px-3.5 py-3 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words text-card-foreground">{{ t.text }}</pre>
      </section>
    </template>
    <pre v-else data-arguments class="max-h-48 overflow-auto rounded-xl border border-notice-border/70 bg-card/80 px-3.5 py-3 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words text-card-foreground">{{ pretty }}</pre>
    <!-- Stacked full width on a phone, a row from sm up. Only "Approve once" is solid; the wider grants are quieter. -->
    <div v-if="approval.canApprove || approval.canDeny || approval.listening" class="flex flex-col gap-2 pt-1 sm:flex-row sm:flex-wrap sm:justify-end">
      <Button v-if="approval.canApprove" data-approve type="button" size="lg" class="w-full sm:w-auto" :disabled="busy" @click="$emit('approve')">Approve once</Button>
      <Button v-if="turnOffered" data-approve-turn type="button" size="lg" variant="secondary" class="w-full sm:w-auto" :disabled="busy" @click="$emit('approveTurn')">Allow for this reply</Button>
      <Button v-if="approval.canApprove && approval.canAlwaysAllow" data-approve-always type="button" size="lg" variant="secondary" class="w-full sm:w-auto" :disabled="busy" @click="$emit('approveAlways')">Always allow</Button>
      <Button v-if="approval.canDeny" type="button" size="lg" variant="outline" class="w-full sm:w-auto" :disabled="busy" @click="$emit('deny')">Don't allow</Button>
      <!-- A listening turn (an untagged message to an engaged agent) can be stopped from its card, by anyone who sees it. -->
      <Button v-if="approval.listening" data-send-away type="button" size="lg" variant="ghost" class="w-full sm:w-auto" @click="$emit('sendAway')">Send away {{ agentName }}</Button>
    </div>
    <p v-if="turnOffered" data-turn-label class="text-sm break-words text-notice-foreground/85">{{ turnLine }}</p>
    <p v-if="approval.canApprove && approval.canAlwaysAllow" data-always-label class="text-sm break-words text-notice-foreground/85">{{ alwaysLine }}</p>
    <p v-if="!approval.canApprove" class="flex min-w-0 items-center gap-2 text-sm break-words text-notice-foreground/80">
      <Clock class="size-4 shrink-0" aria-hidden="true" />
      {{ waiting }}
    </p>
  </Alert>
</template>

<style scoped>
/* It arrives once, calmly: the card settles into place and a soft ring opens around it twice, then rests. */
.approval {
  animation:
    approval-in var(--motion-slow) var(--ease-settle) both,
    approval-bloom 1.6s ease-out 0.2s 2;
}
.approval-mark { animation: approval-nod 0.7s var(--ease-settle) 0.35s both; }
@keyframes approval-in {
  from { opacity: 0; scale: 0.97; translate: 0 0.5rem; }
}
@keyframes approval-bloom {
  0% { box-shadow: var(--elevation-1), 0 0 0 0 color-mix(in oklab, var(--notice-strong) 34%, transparent); }
  100% { box-shadow: var(--elevation-1), 0 0 0 0.875rem transparent; }
}
@keyframes approval-nod {
  0% { rotate: 0deg; scale: 0.8; }
  40% { rotate: -10deg; scale: 1.08; }
  70% { rotate: 6deg; }
  100% { rotate: 0deg; scale: 1; }
}
</style>
