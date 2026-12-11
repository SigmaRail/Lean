"""A stand-in for Alpaca's paper API (REST and the trade stream's auth) and traps for QuantConnect, for probe/run.

Usage: python3 stub_alpaca.py <alpaca-port> <quantconnect-port> <log-file> [<trap-port> ...]
Every request is appended to the log as one line: "<server> <method> <path>". The quantconnect port answers
LEAN's API address; each trap port takes any connection, as QuantConnect's hosts would on 80 and 443 (probe/run
points their names here), logs "quantconnect connect <port> <peer>" and closes it.
"""
import base64, hashlib, json, socket, socketserver, struct, sys, threading, uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

LOG = open(sys.argv[3], "a", buffering=1)
NOW = "2026-12-10T15:00:00Z"
ACCOUNT = {"id": str(uuid.uuid4()), "account_number": "PA0STUB000", "status": "ACTIVE", "crypto_status": "ACTIVE",
           "currency": "USD", "buying_power": "200000", "regt_buying_power": "200000", "daytrading_buying_power": "0",
           "non_marginable_buying_power": "100000", "options_buying_power": "100000", "cash": "100000",
           "accrued_fees": "0", "pending_transfer_in": "0", "portfolio_value": "100000", "pattern_day_trader": False,
           "trading_blocked": False, "transfers_blocked": False, "account_blocked": False, "created_at": NOW,
           "trade_suspended_by_user": False, "multiplier": "2", "shorting_enabled": True, "equity": "100000",
           "last_equity": "100000", "long_market_value": "0", "short_market_value": "0", "initial_margin": "0",
           "maintenance_margin": "0", "last_maintenance_margin": "0", "sma": "0", "daytrade_count": 0,
           "options_approved_level": 0, "options_trading_level": 0}


def frame(text):
    data = text.encode()
    head = bytes([0x81])
    if len(data) < 126:
        head += bytes([len(data)])
    else:
        head += bytes([126]) + struct.pack(">H", len(data))
    return head + data


def read_frame(sock):
    def exact(n):
        buf = b""
        while len(buf) < n:
            chunk = sock.recv(n - len(buf))
            if not chunk:
                raise ConnectionError
            buf += chunk
        return buf
    b1, b2 = exact(2)
    opcode, length = b1 & 0x0F, b2 & 0x7F
    if length == 126:
        length = struct.unpack(">H", exact(2))[0]
    elif length == 127:
        length = struct.unpack(">Q", exact(8))[0]
    mask = exact(4) if b2 & 0x80 else b"\0\0\0\0"
    payload = bytes(b ^ mask[i % 4] for i, b in enumerate(exact(length)))
    return opcode, payload


class Alpaca(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_name = "alpaca"

    def log_message(self, *args):
        pass

    def answer(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def handle_any(self):
        LOG.write(f"{self.server_name} {self.command} {self.path}\n")
        length = int(self.headers.get("Content-Length") or 0)
        if length:
            self.rfile.read(length)
        if self.server_name != "alpaca":
            return self.answer(404, {"message": "not found"})
        if self.headers.get("Upgrade", "").lower() == "websocket":
            return self.socket()
        path = self.path.split("?")[0]
        if path == "/v2/account":
            return self.answer(200, ACCOUNT)
        if path in ("/v2/positions", "/v2/orders", "/v2/assets"):
            return self.answer(200, [])
        return self.answer(404, {"code": 40410000, "message": "not found"})

    do_GET = do_POST = do_PATCH = do_DELETE = handle_any

    def socket(self):
        accept = base64.b64encode(hashlib.sha1((self.headers["Sec-WebSocket-Key"] +
                                                "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
        self.send_response(101)
        self.send_header("Upgrade", "websocket")
        self.send_header("Connection", "Upgrade")
        self.send_header("Sec-WebSocket-Accept", accept)
        self.end_headers()
        self.wfile.flush()
        sock = self.connection
        try:
            while True:
                opcode, payload = read_frame(sock)
                if opcode == 8:
                    return
                if opcode not in (1, 2):
                    continue
                action = json.loads(payload).get("action")
                LOG.write(f"alpaca socket {self.path} {action}\n")
                if action in ("auth", "authenticate"):
                    sock.sendall(frame(json.dumps({"stream": "authorization", "data": {"action": "authenticate", "status": "authorized"}})))
                elif action == "listen":
                    sock.sendall(frame(json.dumps({"stream": "listening", "data": {"streams": ["trade_updates"]}})))
        except (ConnectionError, OSError, ValueError):
            return


class QuantConnect(Alpaca):
    server_name = "quantconnect"


class Trap(socketserver.BaseRequestHandler):
    def handle(self):
        LOG.write(f"quantconnect connect {self.server.server_address[1]} {self.client_address[0]}\n")


for port, handler in ((int(sys.argv[1]), Alpaca), (int(sys.argv[2]), QuantConnect)):
    server = ThreadingHTTPServer(("0.0.0.0", port), handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
for port in sys.argv[4:]:
    server = socketserver.ThreadingTCPServer(("0.0.0.0", int(port)), Trap)
    threading.Thread(target=server.serve_forever, daemon=True).start()
LOG.write("ready\n")
threading.Event().wait()
