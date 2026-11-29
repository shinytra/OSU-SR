# OSU SR relay (Cloudflare Worker)

Fallback for the P2P versus mode: when two PCs can't connect directly (UPnP / NAT hole punching failed),
both games connect to this relay with the room code and it copies what one sends to the other.
It runs on the free Cloudflare plan (one Durable Object per match, no storage, the game data is never read).

## Deploy (once)

```
cd relay
npm install
npx wrangler login      # opens the browser, log in to your Cloudflare account
npx wrangler deploy     # prints https://osu-sr-relay.<your-subdomain>.workers.dev
```

Then in the game (versus screen) paste `wss://osu-sr-relay.<your-subdomain>.workers.dev` in the "Relais" field, **on both PCs**
(it is the default in `VersusRelay.DEFAULT_URL`, so only needed when you deploy your own).

## Free plan limits

Workers: 100,000 requests/day; each WebSocket message received costs 1/20 of a request. A versus match sends a few messages per second
(scores, pings), so a match costs a few thousand requests at most. Maps are **not** sent through the relay (the "send missing maps" option is ignored when relayed:
both players need the maps beforehand), to stay far from the quota.
