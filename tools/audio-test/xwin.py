"""
Keep the game's window behind everything on X11 (no xdotool or wmctrl needed): libX11 through ctypes and the
EWMH hints every common window manager understands (_NET_WM_STATE_BELOW, _NET_ACTIVE_WINDOW).
"""
import ctypes
import ctypes.util
import os

_x = ctypes.cdll.LoadLibrary(ctypes.util.find_library("X11") or "libX11.so.6")
_x.XOpenDisplay.restype = ctypes.c_void_p
_x.XOpenDisplay.argtypes = [ctypes.c_char_p]
_x.XDefaultRootWindow.restype = ctypes.c_ulong
_x.XDefaultRootWindow.argtypes = [ctypes.c_void_p]
_x.XInternAtom.restype = ctypes.c_ulong
_x.XInternAtom.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int]
_x.XGetWindowProperty.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_long, ctypes.c_long,
                                  ctypes.c_int, ctypes.c_ulong, ctypes.POINTER(ctypes.c_ulong),
                                  ctypes.POINTER(ctypes.c_int), ctypes.POINTER(ctypes.c_ulong),
                                  ctypes.POINTER(ctypes.c_ulong), ctypes.POINTER(ctypes.c_void_p)]
_x.XSendEvent.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_long, ctypes.c_void_p]
_x.XLowerWindow.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
_x.XFlush.argtypes = [ctypes.c_void_p]
_x.XFree.argtypes = [ctypes.c_void_p]
_x.XCloseDisplay.argtypes = [ctypes.c_void_p]

SUBSTRUCTURE = (1 << 19) | (1 << 20)   # SubstructureNotifyMask | SubstructureRedirectMask


class _ClientMessage(ctypes.Structure):
    _fields_ = [("type", ctypes.c_int), ("serial", ctypes.c_ulong), ("send_event", ctypes.c_int),
                ("display", ctypes.c_void_p), ("window", ctypes.c_ulong), ("message_type", ctypes.c_ulong),
                ("format", ctypes.c_int), ("data", ctypes.c_long * 5)]


class _Event(ctypes.Union):
    _fields_ = [("xclient", _ClientMessage), ("pad", ctypes.c_long * 24)]


class Windows:
    def __init__(self):
        self.d = _x.XOpenDisplay(os.environ.get("DISPLAY", ":0").encode())
        if not self.d:
            raise RuntimeError("no X display")
        self.root = _x.XDefaultRootWindow(self.d)

    def close(self):
        _x.XCloseDisplay(self.d)

    def _atom(self, name):
        return _x.XInternAtom(self.d, name.encode(), 0)

    def _prop(self, window, name, kind=None):
        actual, fmt, n, after = ctypes.c_ulong(), ctypes.c_int(), ctypes.c_ulong(), ctypes.c_ulong()
        data = ctypes.c_void_p()
        req = self._atom(kind) if kind else 0   # 0: AnyPropertyType
        if _x.XGetWindowProperty(self.d, window, self._atom(name), 0, 4096, 0, req, ctypes.byref(actual),
                                 ctypes.byref(fmt), ctypes.byref(n), ctypes.byref(after), ctypes.byref(data)) != 0 \
                or not data.value:
            return []
        try:
            if fmt.value != 32:
                return []
            arr = ctypes.cast(data, ctypes.POINTER(ctypes.c_ulong))   # format 32 is returned as longs
            return [arr[i] for i in range(n.value)]
        finally:
            _x.XFree(data)

    def _message(self, window, kind, values):
        ev = _Event()
        ev.xclient.type = 33   # ClientMessage
        ev.xclient.send_event = 1
        ev.xclient.window = window
        ev.xclient.message_type = self._atom(kind)
        ev.xclient.format = 32
        for i, v in enumerate(values):
            ev.xclient.data[i] = v
        _x.XSendEvent(self.d, self.root, 0, SUBSTRUCTURE, ctypes.byref(ev))
        _x.XFlush(self.d)

    def active(self):
        w = self._prop(self.root, "_NET_ACTIVE_WINDOW")
        return w[0] if w else 0

    def of_pids(self, pids):
        return [w for w in self._prop(self.root, "_NET_CLIENT_LIST")
                if (self._prop(w, "_NET_WM_PID") or [None])[0] in pids]

    def push_back(self, window):
        """Below every other window, for good (_NET_WM_STATE add BELOW), and lowered now."""
        self._message(window, "_NET_WM_STATE", [1, self._atom("_NET_WM_STATE_BELOW"), 0, 2, 0])
        _x.XLowerWindow(self.d, window)
        _x.XFlush(self.d)

    def activate(self, window):
        """Give focus back (source 2: a pager, which window managers obey without focus-stealing checks)."""
        if window:
            self._message(window, "_NET_ACTIVE_WINDOW", [2, 0, 0, 0, 0])
