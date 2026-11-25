"""The workspace's network relay.

The runtime image carries this file at /usr/local/libexec/meshstead/egress.py and runs it as
`meshstead-egress -I -S /usr/local/libexec/meshstead/egress.py`, where meshstead-egress is a symlink to python3. The symlink
gives the process a name of its own, so `pkill python` and `pkill -f python` in a command do not end it.

It listens on 127.0.0.1:3128, the address the proxy variables name. For each connection it opens
/run/meshstead/egress.sock, the socket the sandbox service binds for this workspace, and copies bytes both ways. It reads
no byte as a request, logs no byte, and decides nothing: the core decides every connection.

One thread, one selectors loop, never a thread per connection: the container's pids limit is 256. At most 64 connections
are open at once; the 65th is closed. When the socket cannot be opened, the connection is answered 503 with a sentence.
The process exits 1 when it cannot bind.

In a microVM the guest agent starts it, as a user of its own, and three variables change where it listens and where it relays;
nothing else changes:
- MESHSTEAD_EGRESS_LISTEN_FD=<n>: the listener is descriptor n, which the agent bound on 127.0.0.1:3128 once for the guest's
  life and hands to every start of this process. So a restart never leaves the port free for a command to take. It is used
  as it is, never bound; a descriptor that is not a listening TCP socket on 127.0.0.1:3128 ends the process (exit 1).
- MESHSTEAD_EGRESS_SOCKET_FD=<n>: a second listener, descriptor n: the socket file itself, which the agent bound in the guest at the
  path above. Its clients are relayed and counted as the port's are. A descriptor that is not a listening Unix stream socket ends the
  process (exit 1).
- MESHSTEAD_EGRESS_VSOCK=<cid>:<port>: each connection is relayed to that vsock address instead of the socket file. There it
  is the host (CID 2) on port 3128, which the VMM turns into a connection to the sandbox service's socket for this machine.

Python 3 standard library only.
"""

import errno
import os
import selectors
import socket
import sys

LISTEN_ADDRESS = ("127.0.0.1", 3128)
UPSTREAM_PATH = "/run/meshstead/egress.sock"
LISTEN_FD_VARIABLE = "MESHSTEAD_EGRESS_LISTEN_FD"
SOCKET_FD_VARIABLE = "MESHSTEAD_EGRESS_SOCKET_FD"
VSOCK_VARIABLE = "MESHSTEAD_EGRESS_VSOCK"
MAX_CONNECTIONS = 64
CHUNK = 65536

SENTENCE = b"the workspace's network relay isn't running"
UNAVAILABLE = (
    b"HTTP/1.1 503 Service Unavailable\r\n"
    b"Content-Type: text/plain\r\n"
    b"Connection: close\r\n"
    b"Content-Length: " + str(len(SENTENCE)).encode("ascii") + b"\r\n"
    b"\r\n" + SENTENCE
)


class Side:
    """One socket of a connection. `peer` is the other socket of the pair."""

    __slots__ = ("sock", "peer", "pending", "eof", "shut", "closed", "events", "connecting")

    def __init__(self, sock, connecting=False):
        self.sock = sock
        self.peer = None
        self.pending = b""  # bytes read from the peer, not yet written to this socket
        self.eof = False  # this socket has been read to its end
        self.shut = False  # this socket's write side has been closed, after everything for it was written
        self.closed = False
        self.events = 0
        self.connecting = connecting  # an upstream whose connect has not completed yet (vsock connects in the background)


class Relay:
    def __init__(self, vsock=None):
        self.selector = selectors.DefaultSelector()
        self.count = 0
        self.vsock = vsock  # (cid, port) to relay to over vsock, or None for the socket file

    def run(self, listeners):
        for listener in listeners:
            self.selector.register(listener, selectors.EVENT_READ, None)
        while True:
            for key, mask in self.selector.select():
                if key.data is None:
                    self.accept(key.fileobj)
                else:
                    self.serve(key.data, mask)

    def accept(self, listener):
        try:
            client, _ = listener.accept()
        except OSError:
            return
        if self.count >= MAX_CONNECTIONS:
            client.close()
            return
        client.setblocking(False)
        upstream, connecting = self.open_upstream()
        if upstream is None:
            self.refuse(client)
            return
        a, b = Side(client), Side(upstream, connecting)
        a.peer, b.peer = b, a
        self.count += 1
        self.refresh(a)
        self.refresh(b)

    def open_upstream(self):
        """The upstream socket and whether its connect is still under way; (None, False) when it cannot be opened."""
        if self.vsock is None:
            sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            address = UPSTREAM_PATH
        else:
            try:
                sock = socket.socket(socket.AF_VSOCK, socket.SOCK_STREAM)
            except (OSError, AttributeError):
                return None, False
            address = self.vsock
        sock.setblocking(False)
        try:
            error = sock.connect_ex(address)
        except OSError:
            error = errno.EIO
        # A socket file connects at once or not at all; a vsock connect completes later (its socket turns writable).
        if error == 0:
            return sock, False
        if error == errno.EINPROGRESS and self.vsock is not None:
            return sock, True
        sock.close()
        return None, False

    def refuse(self, client):
        try:
            client.send(UNAVAILABLE)
            client.shutdown(socket.SHUT_WR)
        except OSError:
            pass
        client.close()

    def serve(self, side, mask):
        if side.closed:
            return
        if side.connecting:
            self.connected(side)
            if not side.closed:
                self.refresh(side)
                self.refresh(side.peer)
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
            self.refresh(side.peer)

    def connected(self, side):
        """An upstream's connect has ended: on success the pair relays; otherwise the client is answered 503."""
        try:
            error = side.sock.getsockopt(socket.SOL_SOCKET, socket.SO_ERROR)
        except OSError as failure:
            error = failure.errno or errno.EIO
        if error == 0:
            side.connecting = False
            return
        client = side.peer.sock
        side.peer.closed = True  # the client is answered and closed here, not by drop
        if side.peer.events:
            self.selector.unregister(client)
            side.peer.events = 0
        self.drop(side)
        self.refuse(client)

    def pull(self, side):
        try:
            data = side.sock.recv(CHUNK)
        except BlockingIOError:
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
        if side.connecting:
            wanted = selectors.EVENT_WRITE
        elif not side.eof and not side.peer.pending and not side.peer.connecting:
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
            if each.closed:
                continue
            each.closed = True
            if each.events:
                try:
                    self.selector.unregister(each.sock)
                except (KeyError, ValueError):
                    pass
                each.events = 0
            each.sock.close()
        self.count -= 1


def handed_listener(text):
    """The listener the agent handed over as descriptor `text`, or None when it is not a listening TCP socket on LISTEN_ADDRESS."""
    try:
        listener = socket.socket(fileno=int(text))
    except (OSError, ValueError):
        return None
    try:
        if (listener.family == socket.AF_INET and listener.type == socket.SOCK_STREAM
                and listener.getsockopt(socket.SOL_SOCKET, socket.SO_ACCEPTCONN) == 1
                and listener.getsockname() == LISTEN_ADDRESS):
            return listener
    except OSError:
        pass
    listener.close()
    return None


def handed_socket(text):
    """The Unix listener the agent handed over as descriptor `text`, or None when it is not a listening Unix stream socket."""
    try:
        listener = socket.socket(fileno=int(text))
    except (OSError, ValueError):
        return None
    try:
        if (listener.family == socket.AF_UNIX and listener.type == socket.SOCK_STREAM
                and listener.getsockopt(socket.SOL_SOCKET, socket.SO_ACCEPTCONN) == 1):
            return listener
    except OSError:
        pass
    listener.close()
    return None


def vsock_address(text):
    """`<cid>:<port>` as (cid, port), or None."""
    cid, colon, port = text.partition(":")
    if not colon or not cid.isdigit() or not port.isdigit():
        return None
    return int(cid), int(port)


def main():
    vsock = None
    if VSOCK_VARIABLE in os.environ:
        vsock = vsock_address(os.environ[VSOCK_VARIABLE])
        if vsock is None:
            sys.stderr.write("meshstead-egress: %s is not <cid>:<port>\n" % VSOCK_VARIABLE)
            return 1
    if LISTEN_FD_VARIABLE in os.environ:
        listener = handed_listener(os.environ[LISTEN_FD_VARIABLE])
        if listener is None:
            sys.stderr.write("meshstead-egress: descriptor %s is not a listener on %s:%d\n"
                             % ((os.environ[LISTEN_FD_VARIABLE],) + LISTEN_ADDRESS))
            return 1
    else:
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            listener.bind(LISTEN_ADDRESS)
            listener.listen(128)
        except OSError as error:
            sys.stderr.write("meshstead-egress: cannot listen on %s:%d: %s\n" % (LISTEN_ADDRESS + (error.strerror,)))
            return 1
    listeners = [listener]
    if SOCKET_FD_VARIABLE in os.environ:
        unix = handed_socket(os.environ[SOCKET_FD_VARIABLE])
        if unix is None:
            sys.stderr.write("meshstead-egress: descriptor %s is not a listening Unix socket\n" % os.environ[SOCKET_FD_VARIABLE])
            return 1
        listeners.append(unix)
    for each in listeners:
        each.setblocking(False)
    Relay(vsock).run(listeners)
    return 0


if __name__ == "__main__":
    sys.exit(main())
