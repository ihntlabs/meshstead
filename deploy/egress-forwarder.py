"""The workspace's network relay.

The runtime image carries this file at /usr/local/libexec/meshstead/egress.py and runs it as
`meshstead-egress -I /usr/local/libexec/meshstead/egress.py`, where meshstead-egress is a symlink to python3. The symlink
gives the process a name of its own, so `pkill python` and `pkill -f python` in a command do not end it.

It listens on 127.0.0.1:3128, the address the proxy variables name. For each connection it opens
/run/meshstead/egress.sock, the socket the sandbox service binds for this workspace, and copies bytes both ways. It reads
no byte as a request, logs no byte, and decides nothing: the core decides every connection.

One thread, one selectors loop, never a thread per connection: the container's pids limit is 256. At most 64 connections
are open at once; the 65th is closed. When the socket cannot be opened, the connection is answered 503 with a sentence.
The process exits 1 when it cannot bind.

Python 3 standard library only.
"""

import selectors
import socket
import sys
import time

LISTEN_ADDRESS = ("127.0.0.1", 3128)
UPSTREAM_PATH = "/run/meshstead/egress.sock"
MAX_CONNECTIONS = 64
CHUNK = 65536
# A refused connection is read and discarded for this long before it is closed: closing a socket that still has unread
# bytes sends a reset, and the client could lose the answer.
DRAIN_SECONDS = 5.0

SENTENCE = b"the workspace's network relay isn't running"
UNAVAILABLE = (
    b"HTTP/1.1 503 Service Unavailable\r\n"
    b"Content-Type: text/plain\r\n"
    b"Connection: close\r\n"
    b"Content-Length: " + str(len(SENTENCE)).encode("ascii") + b"\r\n"
    b"\r\n" + SENTENCE
)


class Side:
    """One socket of a connection. `peer` is the other socket of the pair, or None for a refused connection being drained."""

    __slots__ = ("sock", "peer", "pending", "eof", "shut", "closed", "events", "deadline")

    def __init__(self, sock):
        self.sock = sock
        self.peer = None
        self.pending = b""  # bytes read from the peer, not yet written to this socket
        self.eof = False  # this socket has been read to its end
        self.shut = False  # this socket's write side has been closed, after everything for it was written
        self.closed = False
        self.events = 0
        self.deadline = None


class Relay:
    def __init__(self):
        self.selector = selectors.DefaultSelector()
        self.count = 0
        self.draining = set()

    def run(self, listener):
        self.selector.register(listener, selectors.EVENT_READ, None)
        while True:
            for key, mask in self.selector.select(timeout=1.0):
                if key.data is None:
                    self.accept(listener)
                else:
                    self.serve(key.data, mask)
            self.expire()

    def accept(self, listener):
        try:
            client, _ = listener.accept()
        except OSError:
            return
        if self.count >= MAX_CONNECTIONS:
            client.close()
            return
        client.setblocking(False)
        upstream = self.open_upstream()
        if upstream is None:
            self.refuse(client)
            return
        a, b = Side(client), Side(upstream)
        a.peer, b.peer = b, a
        self.count += 1
        self.refresh(a)
        self.refresh(b)

    @staticmethod
    def open_upstream():
        sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        sock.setblocking(False)
        try:
            sock.connect(UPSTREAM_PATH)
        except OSError:
            sock.close()
            return None
        return sock

    def refuse(self, client):
        try:
            client.send(UNAVAILABLE)
            client.shutdown(socket.SHUT_WR)
        except OSError:
            client.close()
            return
        side = Side(client)
        side.deadline = time.monotonic() + DRAIN_SECONDS
        self.draining.add(side)
        self.count += 1
        self.refresh(side)

    def serve(self, side, mask):
        if side.closed:
            return
        try:
            if mask & selectors.EVENT_WRITE:
                self.flush(side)
            if mask & selectors.EVENT_READ and not side.closed:
                self.pull(side)
        except OSError:
            self.drop(side)
            return
        if not side.closed:
            self.refresh(side)
            if side.peer is not None:
                self.refresh(side.peer)

    def pull(self, side):
        try:
            data = side.sock.recv(CHUNK)
        except BlockingIOError:
            return
        if side.peer is None:
            if not data:
                self.drop(side)
            return
        if not data:
            side.eof = True
            self.finish(side.peer)
            return
        side.peer.pending = data
        self.flush(side.peer)

    def flush(self, side):
        if side.pending:
            try:
                sent = side.sock.send(side.pending)
            except BlockingIOError:
                sent = 0
            side.pending = side.pending[sent:]
        self.finish(side)

    def finish(self, side):
        """Once the peer has ended and everything it sent is written, end this socket's writing too."""
        peer = side.peer
        if peer.eof and not side.pending and not side.shut:
            side.sock.shutdown(socket.SHUT_WR)
            side.shut = True
        if side.shut and peer.shut:
            self.drop(side)

    def refresh(self, side):
        wanted = 0
        if not side.eof and (side.peer is None or not side.peer.pending):
            wanted |= selectors.EVENT_READ
        if side.pending:
            wanted |= selectors.EVENT_WRITE
        if wanted == side.events or side.closed:
            return
        if side.events == 0:
            self.selector.register(side.sock, wanted, side)
        elif wanted == 0:
            self.selector.unregister(side.sock)
        else:
            self.selector.modify(side.sock, wanted, side)
        side.events = wanted

    def drop(self, side):
        if side.closed:
            return
        for each in (side, side.peer):
            if each is None or each.closed:
                continue
            each.closed = True
            if each.events:
                try:
                    self.selector.unregister(each.sock)
                except (KeyError, ValueError):
                    pass
                each.events = 0
            each.sock.close()
            self.draining.discard(each)
        self.count -= 1

    def expire(self):
        now = time.monotonic()
        for side in [s for s in self.draining if s.deadline <= now]:
            self.drop(side)


def main():
    listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    try:
        listener.bind(LISTEN_ADDRESS)
        listener.listen(128)
    except OSError as error:
        sys.stderr.write("meshstead-egress: cannot listen on %s:%d: %s\n" % (LISTEN_ADDRESS + (error.strerror,)))
        return 1
    listener.setblocking(False)
    Relay().run(listener)
    return 0


if __name__ == "__main__":
    sys.exit(main())
