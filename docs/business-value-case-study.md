# Business value case study: Conversation Radar

This case study goes with the reference architecture [Agentic conversation search for Dynamics 365 Contact Center](agentic-conversation-search-dynamics-365-contact-center.md). It estimates the value of the solution for Contoso, a made-up company. No customer data or figures are used anywhere. Every input below is an assumption you should replace with your own numbers, and every result is calculated from those inputs. Once the solution is live, the API reports the real cost and timing of each question (time, tokens, conversations checked and discarded), so after the first week you can swap the estimates for measurements.

## Summary

Today, answering "which conversations talk about X?" means reading transcripts one at a time. With the example inputs below, going through one month of conversations takes about 16 hours of reading. Conversation Radar checks the same month by running one verifier per conversation in parallel, quotes the evidence for each match and spends about USD 0.23 in Azure OpenAI tokens. Eight questions like that a month save roughly 130 hours of analyst time.

| | Reading by hand | Conversation Radar |
|---|---|---|
| Check every conversation in a month | About 16 hours (calculated) | One exhaustive pass, a few minutes at most, about 0.4 million tokens (calculated) |
| Answer a question across the whole history | Days of reading, so in practice nobody does it | Verified mode: one planner call plus 40 verifications, about 36,000 tokens (calculated) |
| Rare topics (0.5% of conversations) | A 5% sample misses them completely 88% of the time (calculated) | Exhaustive mode reads every conversation in the date range |
| Evidence | Whatever the reader writes down | Exact quotes, checked by code, with a link to the record |
| Who can ask | Whoever has the time | Any supervisor in the workspace, and any manager through a Copilot Studio agent |

## Assumptions

| Id | Assumption | Example value |
|---|---|---|
| A1 | Conversations closed per month (one queue or a mid-size contact center) | 500 |
| A2 | Visible text per conversation, without the bot's canned messages | 1,200 characters, about 340 tokens |
| A3 | How fast a reviewer reads chat text | 1,000 characters a minute |
| A4 | Time to find, open and close a conversation record | 45 seconds |
| A5 | Questions per month that need a whole month checked | 8 |
| A6 | Cost of an analyst hour, overheads included | 35 EUR |
| A7 | Share of conversations about a rare topic | 0.5% |
| A8 | Size of a manual review sample | 5% of the month |
| A9 | Tokens each verification adds on top of the transcript (instructions, question, rule) and returns | 400 in, 100 out |
| A10 | Example prices for the small model (check current Azure OpenAI prices for your region and deployment type) | USD 0.40 per million input tokens, USD 1.60 per million output tokens |

## The problem

Contoso talks to its customers on WhatsApp and web chat through Dynamics 365 Contact Center. A Copilot Studio bot answers first and passes the customer to a person when needed. Category, service and quality managers keep asking things the standard reports can't answer, because the answer is in what people wrote, not in a field:

- Which products do customers ask for, and which ones can't they find?
- Where do customers complain about late deliveries or being charged twice?
- What do customers ask the bot just before they ask for a person?

Each transcript is stored as one JSON document per conversation, so answering any of these means opening conversations one by one.

## How it's done today

Reading everything: one conversation takes A2 / A3 + A4, that is 1.2 + 0.75, so roughly 2 minutes. A month of 500 conversations comes to about 16 hours.

Reading a sample: the usual shortcut is to read a few conversations and extrapolate, and rare topics get lost that way. If a topic shows up in 0.5% of conversations (A7) and you read a 5% sample (A8), which is 25 conversations, the chance of not seeing it even once is (1 - 0.005) to the power of 25, about 88%.

## What the solution does

A Dataverse plug-in copies every closed conversation to Azure Blob Storage, and the API indexes it. For each question, a planner agent writes a search plan and a rule for what counts as relevant. Hybrid retrieval (vectors plus BM25) proposes candidates, and verifier agents read each candidate in full and keep it only when it meets the rule, quoting the exact words, which code then checks against the transcript. Supervisors use a page inside the Customer Service workspace that respects Dataverse security roles, and managers can ask the same thing from Teams or Microsoft 365 Copilot through a Copilot Studio agent that calls the search as an MCP tool. The [reference architecture](agentic-conversation-search-dynamics-365-contact-center.md) has the details.

## Value model

Per question: when a question needs a whole month checked, it replaces about 16 hours of reading. In exhaustive mode that means 500 verifications, each with 340 + 400 input tokens and 100 output tokens. That adds up to about 0.37 million input and 0.05 million output tokens, or roughly USD 0.23 at the A10 prices. A verified question over the whole history costs one planner call plus 40 verifications, around 36,000 tokens.

Per month, with 8 such questions (A5):

- reading saved: 8 times 16.25 hours, about 130 hours a month;
- at 35 EUR an hour (A6), about 4,550 EUR of analyst time;
- running cost: 8 times USD 0.23, about USD 1.80 of Azure OpenAI a month, plus a few cents of embeddings for new conversations, an App Service plan costing a few tens of euros and Blob Storage for a few megabytes of JSON.

What the hours don't capture:

- You read everything instead of a sample, so rare topics show up.
- Every finding comes with the customer's exact words and a link to the record, so people can check it and pass it on.
- There are no secrets in the data path (managed identities everywhere), the page respects Dataverse security roles, and the agent tool never returns a customer's name or phone number.
- Managers can ask from Teams or Microsoft 365 Copilot through an agent, without learning a new screen.
- There's no extra search service or data platform to run; the index is a cache rebuilt from Blob Storage.

## Risks and limits

| Risk | How it's handled |
|---|---|
| Verified mode can miss conversations when the question is abstract | Run exhaustive mode over a date range, and measure the gap on a labeled set of questions before trusting the counts |
| The model can answer differently on borderline conversations | Every answer shows how many conversations were checked, discarded or failed; treat counts as trends and the quotes as the facts |
| The agent path doesn't filter by record permissions | Limit who can get a token for the API (assignment required), keep the tool's output minimal and use data policies on the connector; add on-behalf-of checks against Dataverse if needed |
| Transcripts contain personal data | Private storage account, Blob Storage and Azure OpenAI in the customer's region, same retention as Dynamics 365 |
| A single instance (SQLite index) | Azure AI Search takes over the index when one instance is no longer enough; Blob Storage stays the source of truth |

## What to measure after go-live

1. Quality: precision and recall per question on a labeled set of 10 to 20 questions, comparing verified and exhaustive mode, after every prompt or model change.
2. Adoption: questions asked per week and per user, both from the page and through the agent.
3. Outcomes: decisions made from the findings (new bot topics, catalog or delivery fixes) and the change in related contacts.
4. Cost: tokens and hosting per month, taken from the API's logs, compared with the reading hours saved (time A3 and A4 with a stopwatch on ten conversations).
