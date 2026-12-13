<script setup lang="ts">
import { ChevronRight, Clock, ShieldCheck, Zap } from '@lucide/vue'
import { computed, useId } from 'vue'
import type { Approval } from '../types'
import { mailArguments, prettyArguments, reasonParts, skillArguments } from '../lib/approvalArguments'
import { Alert } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'

const props = defineProps<{ approval: Approval; agentName: string; busy?: boolean; showYoloAction?: boolean }>()
defineEmits<{ approve: []; approveTurn: []; approveAlways: []; approveYolo: [durationMinutes: number]; deny: []; sendAway: [] }>()

/** Ties each wider grant to the line directly beneath it, so a screen reader reads what the button covers with its name. */
const id = useId()
const turnLineId = `${id}-turn`
const alwaysLineId = `${id}-always`

/** Every card's arguments, as pretty JSON with invisible and reordering characters written out. */
const pretty = computed(() => prettyArguments(props.approval.arguments))

/**
 * A skill save's card (skills plan, Ruling 32): the steps, a file's content, a patch's find and replace and a note are what a
 * person must read before they approve, so each is shown as text with its size, its lines kept, instead of one JSON string.
 */
const skill = computed(() => (props.approval.tool === 'skill_manage' ? skillArguments(props.approval.arguments) : null))

/** Email preview for `mail_send` and `mail_draft` cards: recipients, subject, and body stay visible without expanding Details. */
const mail = computed(() =>
  props.approval.tool === 'mail_send' || props.approval.tool === 'mail_draft' ? mailArguments(props.approval.arguments) : null,
)

/** The warning, and apart from it the whole of what will run or be written. */
const reason = computed(() => reasonParts(props.approval.tool, props.approval.reason))

/** What "Always allow" sets up, in the server's words when it sent them; never an empty "Always allow: ." */
const alwaysLine = computed(() =>
  props.approval.standingLabel
    ? `Always allow: ${props.approval.standingLabel}. You can revoke this in Settings.`
    : `Allow ${props.agentName} to do this without asking. You can revoke this in Settings.`,
)
const alwaysOffered = computed(() => props.approval.canApprove && props.approval.canAlwaysAllow)

/**
 * "Allow for this reply" covers every later call its key matches, not only the one shown, so it is offered only with the
 * server's words for that reach. A card from before those words existed offers once and deny. The server offers it only where
 * the same card can come back within one reply; a deletion is approved once.
 */
const turnOffered = computed(() => props.approval.canApprove && props.approval.canAllowTurn && !!props.approval.turnLabel)
const turnLine = computed(() => `${props.approval.turnLabel}, without asking you again.`)

const waiting = computed(() =>
  props.approval.target === 'person'
    ? `Only ${props.approval.ownerName} can approve this.`
    : `Waiting for ${props.approval.ownerName} or an admin to decide.`,
)

const argumentsBlock =
  'max-h-48 overflow-auto rounded-xl border border-notice-border/70 bg-card/80 px-3.5 py-3 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words text-card-foreground'
</script>

<template>
  <!-- A decision, not an alarm: lavender, set apart from the conversation. It says what it asks, and the details fold away. -->
  <Alert class="approval flex min-w-0 flex-col gap-3 rounded-2xl border-notice-border bg-notice p-4 text-notice-foreground shadow-soft sm:p-5">
    <div class="flex items-start gap-3">
      <span class="approval-mark grid size-10 shrink-0 place-items-center rounded-xl bg-notice-strong/15 text-notice-strong" aria-hidden="true">
        <ShieldCheck class="size-5" />
      </span>
      <div class="flex min-w-0 flex-1 flex-col gap-1 pt-0.5">
        <p data-title class="text-[1.0625rem] leading-snug font-semibold break-words">{{ agentName }} requires approval</p>
        <!-- The reason leads: the dangers, each on its own line. -->
        <p data-reason class="text-[0.9375rem] leading-relaxed whitespace-pre-wrap break-words text-notice-foreground/85">{{ reason.lead }}</p>
      </div>
    </div>
    <!-- The whole of what will run or be written, once, as code: never folded and never scrolled, so no part of it is out of sight. -->
    <pre
      v-if="reason.shown"
      data-shown
      class="min-w-0 rounded-xl border border-notice-border/70 bg-card/80 px-3.5 py-3 font-mono text-sm leading-relaxed whitespace-pre-wrap break-words text-card-foreground"
    ><template v-for="(part, i) in reason.shown" :key="i"><template v-if="i % 2">{{ part }}</template><span v-else-if="part" class="inline-block max-w-full [overflow-wrap:anywhere]">{{ part }}</span></template></pre>
    <!-- Email body preview: always visible above Details so recipients, subject, and body are inspected before approving. -->
    <div v-if="mail" data-mail-preview class="flex min-w-0 flex-col gap-2 rounded-xl border border-notice-border/70 bg-card/80 px-3.5 py-3 text-card-foreground">
      <div class="flex flex-col gap-0.5 text-xs">
        <p v-if="mail.account" class="break-words"><span class="font-semibold">Account:</span> {{ mail.account }}</p>
        <p class="break-words"><span class="font-semibold">To:</span> {{ mail.to }}</p>
        <p v-if="mail.cc" class="break-words"><span class="font-semibold">Cc:</span> {{ mail.cc }}</p>
        <p class="break-words"><span class="font-semibold">Subject:</span> {{ mail.subject }}</p>
      </div>
      <div class="flex flex-col gap-1 border-t border-notice-border/50 pt-2">
        <p class="text-xs font-medium text-muted-foreground">Body · {{ mail.bodySize }}</p>
        <pre data-mail-body class="max-h-80 overflow-auto font-mono text-xs leading-relaxed whitespace-pre-wrap break-words">{{ mail.body }}</pre>
      </div>
    </div>
    <!-- Closed, except that a skill save's text is what a person must read before approving it: that stays in view. -->
    <details data-details :open="!!skill" class="group min-w-0">
      <summary
        class="flex w-fit max-w-full min-w-0 cursor-pointer list-none items-center gap-1.5 rounded-md py-1 text-sm font-medium text-notice-foreground/85 outline-none select-none hover:text-notice-foreground focus-visible:ring-3 focus-visible:ring-ring/50 [&::-webkit-details-marker]:hidden"
      >
        <ChevronRight class="size-4 shrink-0 transition-transform group-open:rotate-90" aria-hidden="true" />
        <span>Details</span>
        <code class="min-w-0 rounded-md bg-notice-strong/12 px-1.5 py-0.5 font-mono text-[0.88em] break-all">{{ approval.tool }}</code>
      </summary>
      <div class="mt-2 flex min-w-0 flex-col gap-3">
        <template v-if="skill">
          <pre v-if="skill.rest" data-arguments :class="argumentsBlock">{{ skill.rest }}</pre>
          <section v-for="t in skill.texts" :key="t.field" :data-skill-text="t.field" class="flex flex-col gap-1">
            <p data-size class="text-sm font-medium break-words text-notice-foreground/85">{{ t.label }} · {{ t.size }}</p>
            <pre class="max-h-80 overflow-auto rounded-xl border border-notice-border/70 bg-card/80 px-3.5 py-3 font-mono text-xs leading-relaxed whitespace-pre-wrap break-words text-card-foreground">{{ t.text }}</pre>
          </section>
        </template>
        <pre v-else data-arguments :class="argumentsBlock">{{ pretty }}</pre>
      </div>
    </details>
    <!-- The two plain choices weigh the same: neither is the solid, strongest button. Side by side, even on a phone. -->
    <div v-if="approval.canApprove || approval.canDeny" data-decision class="grid grid-cols-2 gap-2 sm:grid-cols-[repeat(2,max-content)]">
      <Button v-if="approval.canApprove" data-approve type="button" size="lg" variant="outline" class="h-auto min-h-11 min-w-0 px-3 py-2 whitespace-normal sm:px-5" :disabled="busy" @click="$emit('approve')">Approve once</Button>
      <Button v-if="approval.canDeny" data-deny type="button" size="lg" variant="outline" class="h-auto min-h-11 min-w-0 px-3 py-2 whitespace-normal sm:px-5" :disabled="busy" @click="$emit('deny')">Deny</Button>
    </div>
    <!-- 1-click approve & enable thread auto-approve on routine YOLO-eligible cards when auto-approve is currently off. -->
    <div
      v-if="approval.canApprove && showYoloAction"
      data-approve-yolo-bar
      class="flex flex-wrap items-center gap-2 rounded-xl border border-status-warning/35 bg-status-warning/10 px-3 py-2 text-xs text-status-warning"
    >
      <span class="flex min-w-0 items-center gap-1.5 font-medium">
        <Zap class="size-3.5 shrink-0" aria-hidden="true" />
        <span>Approve &amp; auto-approve thread:</span>
      </span>
      <div class="flex items-center gap-1.5">
        <Button
          type="button"
          size="sm"
          variant="outline"
          data-approve-yolo="60"
          class="min-h-8 border-status-warning/40 bg-card/80 px-2.5 text-xs text-card-foreground"
          :disabled="busy"
          @click="$emit('approveYolo', 60)"
        >
          1h
        </Button>
        <Button
          type="button"
          size="sm"
          variant="outline"
          data-approve-yolo="480"
          class="min-h-8 border-status-warning/40 bg-card/80 px-2.5 text-xs text-card-foreground"
          :disabled="busy"
          @click="$emit('approveYolo', 480)"
        >
          8h
        </Button>
      </div>
    </div>
    <!-- The wider grants wait behind a fold, so the plain answer is the easy one. Each says what it covers on the line beneath it. -->
    <details v-if="turnOffered || alwaysOffered" data-more class="group min-w-0">
      <summary
        class="flex w-fit max-w-full min-w-0 cursor-pointer list-none items-center gap-1.5 rounded-md py-1 text-sm font-medium text-notice-foreground/85 outline-none select-none hover:text-notice-foreground focus-visible:ring-3 focus-visible:ring-ring/50 [&::-webkit-details-marker]:hidden"
      >
        <ChevronRight class="size-4 shrink-0 transition-transform group-open:rotate-90" aria-hidden="true" />
        <span>More options</span>
      </summary>
      <div class="mt-2 flex min-w-0 flex-col gap-3">
        <div v-if="turnOffered" class="flex min-w-0 flex-col items-start gap-1.5">
          <Button data-approve-turn type="button" variant="outline" class="h-auto pointer-coarse:h-auto min-h-11 min-w-0 px-3 py-2 whitespace-normal sm:px-5" :aria-describedby="turnLineId" :disabled="busy" @click="$emit('approveTurn')">Allow for this reply</Button>
          <p :id="turnLineId" data-turn-label class="text-sm break-words text-notice-foreground/85">{{ turnLine }}</p>
        </div>
        <div v-if="alwaysOffered" class="flex min-w-0 flex-col items-start gap-1.5">
          <Button data-approve-always type="button" variant="outline" class="h-auto pointer-coarse:h-auto min-h-11 min-w-0 px-3 py-2 whitespace-normal sm:px-5" :aria-describedby="alwaysLineId" :disabled="busy" @click="$emit('approveAlways')">Always allow</Button>
          <p :id="alwaysLineId" data-always-label class="text-sm break-words text-notice-foreground/85">{{ alwaysLine }}</p>
        </div>
      </div>
    </details>
    <p v-if="!approval.canApprove" class="flex min-w-0 items-center gap-2 text-sm break-words text-notice-foreground/80">
      <Clock class="size-4 shrink-0" aria-hidden="true" />
      {{ waiting }}
    </p>
    <!-- A listening turn (an untagged message to an engaged agent) can be stopped from its card, by anyone who sees it. -->
    <div v-if="approval.listening" data-listening class="flex min-w-0 flex-col gap-2 border-t border-notice-border/70 pt-3 sm:flex-row sm:items-center sm:justify-between">
      <p class="min-w-0 text-sm break-words text-notice-foreground/85">{{ agentName }} is active in this thread without a mention.</p>
      <Button data-send-away type="button" size="lg" variant="ghost" class="w-full min-w-0 sm:w-auto" @click="$emit('sendAway')">Dismiss {{ agentName }}</Button>
    </div>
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
