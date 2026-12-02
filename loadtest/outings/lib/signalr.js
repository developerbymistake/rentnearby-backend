// SignalR JSON protocol over a raw WebSocket (the app uses WebSockets only with skipNegotiation, so there is no
// negotiate request): handshake {"protocol":"json","version":1} + record separator 0x1E, then framed JSON messages.
import ws from 'k6/ws';
import { Counter, Trend } from 'k6/metrics';
import { WS } from './common.js';

const RS = '\x1e';
export const hubConnected = new Counter('hub_connected');
export const hubDropped = new Counter('hub_dropped');
export const hubEvents = new Counter('hub_events');
export const hubConnectTime = new Trend('hub_connect_ms', true);

// Opens the ONE socket of a user and keeps it for holdSeconds. onOpen(api) may invoke hub methods; onEvent(name, args)
// sees server events (PlanChanged, DmMessage, NotificationReceived ...).
export function hub(u, holdSeconds, onOpen, onEvent) {
  const started = Date.now();
  let handshaken = false;
  let next = 1;
  return ws.connect(`${WS}/hubs/chat?access_token=${encodeURIComponent(u.token)}`, {}, (socket) => {
    const api = {
      invoke(target, args) { socket.send(JSON.stringify({ type: 1, invocationId: String(next++), target, arguments: args }) + RS); },
      close() { socket.close(); },
    };
    socket.on('open', () => socket.send(JSON.stringify({ protocol: 'json', version: 1 }) + RS));
    socket.on('message', (raw) => {
      for (const part of String(raw).split(RS)) {
        if (!part) continue;
        const msg = JSON.parse(part);
        if (!handshaken) {
          handshaken = true;
          if (msg.error) { hubDropped.add(1); socket.close(); return; }
          hubConnected.add(1);
          hubConnectTime.add(Date.now() - started);
          if (onOpen) onOpen(api);
          continue;
        }
        if (msg.type === 6) socket.send(JSON.stringify({ type: 6 }) + RS);        // ping
        else if (msg.type === 1) { hubEvents.add(1); if (onEvent) onEvent(msg.target, msg.arguments); }
        else if (msg.type === 7) { hubDropped.add(1); socket.close(); }           // close from the server
      }
    });
    socket.on('error', () => hubDropped.add(1));
    socket.setInterval(() => socket.send(JSON.stringify({ type: 6 }) + RS), 15000);
    socket.setTimeout(() => socket.close(), holdSeconds * 1000);
  });
}
