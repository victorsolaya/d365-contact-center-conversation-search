import { settings } from './config'

// Dataverse is read with the user's own session: the web resource is served from the same origin as Dynamics 365,
// so each user only sees what their security roles allow.
async function dataverseGet<T>(path: string): Promise<T> {
  const response = await fetch(`/api/data/v9.2/${path}`, {
    headers: { Accept: 'application/json', 'OData-MaxVersion': '4.0', 'OData-Version': '4.0' },
  })
  if (!response.ok) throw new Error(`Dataverse ${response.status}: ${(await response.text()).slice(0, 200)}`)
  return response.json()
}

type EnvironmentVariable = {
  schemaname: string
  defaultvalue: string | null
  environmentvariabledefinition_environmentvariablevalue: { value: string }[]
}

/** The solution's *_ConversationSearch* environment variables: the environment's value, or the default if there isn't one. */
export async function loadSettings() {
  const definitions = await dataverseGet<{ value: EnvironmentVariable[] }>('environmentvariabledefinitions?$select=schemaname,defaultvalue' +
    `&$filter=${encodeURIComponent("contains(schemaname,'_ConversationSearch')")}` +
    '&$expand=environmentvariabledefinition_environmentvariablevalue($select=value)')
  const valueOf = (suffix: string) => {
    const definition = definitions.value.find(candidate => candidate.schemaname.endsWith(`_ConversationSearch${suffix}`))
    return definition?.environmentvariabledefinition_environmentvariablevalue[0]?.value ?? definition?.defaultvalue ?? undefined
  }
  settings.apiUrl = valueOf('ApiUrl') ?? settings.apiUrl
  settings.candidates = Number(valueOf('Candidates') ?? settings.candidates)
  settings.tenantId = valueOf('TenantId') ?? ''
  settings.clientId = valueOf('ClientId') ?? ''
}

const inBatches = <T>(items: T[], batchSize: number) =>
  Array.from({ length: Math.ceil(items.length / batchSize) }, (_, index) => items.slice(index * batchSize, (index + 1) * batchSize))

/** Of the given ids, the conversations the user is allowed to open in Dynamics 365. */
export async function readableConversationIds(conversationIds: string[]): Promise<Set<string>> {
  const readable = new Set<string>()
  for (const batch of inBatches(conversationIds, 50)) {
    const filter = batch.map(conversationId => `activityid eq ${conversationId}`).join(' or ')
    const page = await dataverseGet<{ value: { activityid: string }[] }>(
      `msdyn_ocliveworkitems?$select=activityid&$filter=${encodeURIComponent(filter)}`)
    page.value.forEach(row => readable.add(row.activityid.toLowerCase()))
  }
  return readable
}
