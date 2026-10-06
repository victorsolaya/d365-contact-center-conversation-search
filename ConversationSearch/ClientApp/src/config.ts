// Page settings. Inside Dynamics 365 they come from the solution's environment variables (*_ConversationSearch*,
// see loadSettings in dataverse.ts); outside it, the API serves the page itself and these values apply.
// None of this is secret: the Azure OpenAI key only ever lives on the server.
export const settings = {
  /** API URL as the browser sees it. Empty means the same origin as the page. */
  apiUrl: '',
  /** Candidate conversations checked per verified search. */
  candidates: 40,
  /** Entra app registration (SPA, no secret). Empty means no sign-in, same as the API without Auth:ClientId. */
  tenantId: '',
  clientId: '',
}

/** Inside Dynamics 365 the page is served from /WebResources/ (or /webresources/, depending on where it is opened). */
export const insideDynamics = /\/webresources\//i.test(location.pathname)

// redirect.html sits next to index.html. Inside Dynamics 365, everything before /WebResources/ is removed (Dynamics
// adds a version segment there) and the casing is fixed, so the URI always matches the one registered in Entra.
const folder = insideDynamics ? location.pathname.replace(/^.*?\/webresources\//i, '/WebResources/').replace(/[^/]*$/, '') : '/'
export const redirectUri = `${location.origin}${folder}redirect.html`
