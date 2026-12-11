import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed } from 'vue'
import {
  createAdminWebhook,
  type CreateWebhookInput,
  deleteAdminWebhook,
  getAdminWebhooks,
  revokePreviousWebhookSecret,
  rotateAdminWebhookSecret,
  type RotateWebhookSecretInput,
  updateAdminWebhook,
  type UpdateWebhookInput,
} from '@/features/admin/webhooksApi'
import { keys } from '@/shared/query/keys'

export function useWebhooks() {
  const queryClient = useQueryClient()
  const query = useQuery({
    queryKey: keys.webhooks.admin(),
    queryFn: getAdminWebhooks,
  })

  const webhooks = computed(() => query.data.value ?? [])

  async function invalidate() {
    await queryClient.invalidateQueries({ queryKey: keys.webhooks.root() })
  }

  const createMutation = useMutation({
    mutationFn: (input: CreateWebhookInput) => createAdminWebhook(input),
    onSuccess: invalidate,
  })

  const updateMutation = useMutation({
    mutationFn: ({ id, input }: { id: string; input: UpdateWebhookInput }) => updateAdminWebhook(id, input),
    onSuccess: invalidate,
  })

  const rotateMutation = useMutation({
    mutationFn: ({ id, input }: { id: string; input?: RotateWebhookSecretInput }) => rotateAdminWebhookSecret(id, input),
    onSuccess: invalidate,
  })

  const revokePreviousMutation = useMutation({
    mutationFn: (id: string) => revokePreviousWebhookSecret(id),
    onSuccess: invalidate,
  })

  const deleteMutation = useMutation({
    mutationFn: (id: string) => deleteAdminWebhook(id),
    onSuccess: invalidate,
  })

  return {
    query,
    webhooks,
    createMutation,
    updateMutation,
    rotateMutation,
    revokePreviousMutation,
    deleteMutation,
  }
}
