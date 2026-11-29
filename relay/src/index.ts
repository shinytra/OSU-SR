// OSU SR versus relay: a Cloudflare Worker + Durable Object that connects two players when they can't reach each other directly.
// One room per room secret; the two games connect with WebSocket (role=host / role=guest) and the room copies every message from one to the other.
// The game's own data (JSON lines) is copied as is and never read or kept. Free plan friendly: one Durable Object per match, no storage.

export interface Env {
	ROOMS: DurableObjectNamespace;
}

const ROOM_PATH = /^\/room\/([a-z0-9]{8,32})$/;
const MAX_MESSAGE_BYTES = 256 * 1024;

export default {
	async fetch(request: Request, env: Env): Promise<Response> {
		const url = new URL(request.url);
		const match = ROOM_PATH.exec(url.pathname);

		if (!match)
			return new Response('OSU SR relay: ok\n', { status: 200 });

		if (request.headers.get('Upgrade') !== 'websocket')
			return new Response('WebSocket expected', { status: 426 });

		const role = url.searchParams.get('role');
		if (role !== 'host' && role !== 'guest')
			return new Response('role=host or role=guest expected', { status: 400 });

		const id = env.ROOMS.idFromName(match[1]);
		return env.ROOMS.get(id).fetch(request);
	},
};

export class Room implements DurableObject {
	constructor(private ctx: DurableObjectState, _env: Env) {}

	async fetch(request: Request): Promise<Response> {
		const role = new URL(request.url).searchParams.get('role')!;
		const pair = new WebSocketPair();
		const [client, server] = Object.values(pair);

		// A player who reconnects replaces their previous connection.
		for (const old of this.ctx.getWebSockets(role)) {
			try { old.close(1000, 'replaced'); } catch { /* already closed */ }
		}

		this.ctx.acceptWebSocket(server, [role]);
		this.announceIfPaired();

		return new Response(null, { status: 101, webSocket: client });
	}

	private other(role: string): WebSocket[] {
		return this.ctx.getWebSockets(role === 'host' ? 'guest' : 'host');
	}

	private announceIfPaired(): void {
		const hosts = this.ctx.getWebSockets('host');
		const guests = this.ctx.getWebSockets('guest');

		if (hosts.length > 0 && guests.length > 0) {
			for (const ws of [...hosts, ...guests]) {
				try { ws.send('paired'); } catch { /* closing */ }
			}
		}
	}

	webSocketMessage(ws: WebSocket, message: string | ArrayBuffer): void {
		if (typeof message === 'string')
			return; // text frames are for the relay itself only

		if (message.byteLength > MAX_MESSAGE_BYTES) {
			ws.close(1009, 'message too big');
			return;
		}

		const role = this.ctx.getTags(ws)[0];

		for (const peer of this.other(role)) {
			try { peer.send(message); } catch { /* closing */ }
		}
	}

	webSocketClose(ws: WebSocket, code: number, _reason: string, _wasClean: boolean): void {
		const role = this.ctx.getTags(ws)[0];

		for (const peer of this.other(role)) {
			try { peer.close(1000, 'peer left'); } catch { /* already closed */ }
		}

		try { ws.close(code === 1005 || code === 1006 ? 1000 : code, 'bye'); } catch { /* already closed */ }
	}

	webSocketError(ws: WebSocket): void {
		this.webSocketClose(ws, 1011, 'error', false);
	}
}
