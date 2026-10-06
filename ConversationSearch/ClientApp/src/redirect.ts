// Landing page after Microsoft sign-in: it only hands the response back to the window that opened the sign-in (MSAL 5).
import { broadcastResponseToMainFrame } from '@azure/msal-browser/redirect-bridge'

broadcastResponseToMainFrame()
