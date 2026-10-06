import { PublicClientApplication } from '@azure/msal-browser'
import { redirectUri, settings } from './config'

// Created on first use, once the environment variables have been read.
let msalClient: Promise<PublicClientApplication | null> | undefined
const getMsalClient = () => (msalClient ??= (async () => {
  if (!settings.clientId) return null
  const application = new PublicClientApplication({
    auth: { clientId: settings.clientId, authority: `https://login.microsoftonline.com/${settings.tenantId}`, redirectUri },
    cache: { cacheLocation: 'localStorage' },
  })
  await application.initialize()
  return application
})())
const apiScopes = () => [`api://${settings.clientId}/access_as_user`]

export class LoginRequired extends Error {
  constructor() {
    super('You need to sign in')
  }
}

/** Token for the API: null when sign-in isn't configured; LoginRequired when the user has to click a button. */
export async function apiToken(): Promise<string | null> {
  const application = await getMsalClient()
  if (!application) return null
  try {
    const account = application.getAllAccounts()[0]
    if (account) return (await application.acquireTokenSilent({ scopes: apiScopes(), account })).accessToken
    // Inside Dynamics 365 we already know who the user is, so try without a pop-up first
    // (this fails when the browser blocks third-party cookies).
    const loginHint = dynamicsUserName()
    if (loginHint) return (await application.ssoSilent({ scopes: apiScopes(), loginHint })).accessToken
  } catch {
    // The user has to interact.
  }
  throw new LoginRequired()
}

/** Microsoft sign-in pop-up. Call it from a click, otherwise the browser blocks the pop-up. */
export async function login() {
  const application = await getMsalClient()
  await application!.loginPopup({ scopes: apiScopes() })
}

type XrmContext = { Xrm?: { Utility: { getGlobalContext(): { userSettings: { userName: string } } } } }

function dynamicsUserName(): string | undefined {
  try {
    return (window.parent as unknown as XrmContext).Xrm?.Utility.getGlobalContext().userSettings.userName
  } catch {
    return undefined
  }
}
