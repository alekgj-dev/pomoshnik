# Pomoshnik Bridge: NVDA global plugin for the Pomoshnik voice assistant.
# Contract: ARCHITECTURE.md, section "NVDA bridge (Pomoshnik Bridge add-on)". Change both together.
#
# What it does:
# - Connects (as a client, retrying every 2 s) to the app's per-user named pipe
#   \\.\pipe\pomoshnik-nvda-<username>, JSON lines in both directions.
# - Speaks the assistant's lines through NVDA (his rate, volume, Ctrl to stop, braille), with a lower pitch so he can
#   tell the assistant from NVDA's own screen reading.
# - While the app says it is busy (from the end of his request until the reply has been spoken), NVDA's own speech is
#   suppressed (speech.extensions.filter_speechSequence), so window and focus announcements caused by the agent do not
#   talk over the reply. Busy ends at once when: the app says so, the pipe disconnects, no heartbeat for 5 s, busy has
#   lasted 180 s, or he presses any key other than Ctrl (he takes over). Busy lives only in memory (an NVDA restart
#   ends it). Afterwards NVDA announces the focus once if it changed during busy.
#
# Needs NVDA 2024.2 or newer (filter_speechSequence). From 2025.1 keys are taken from inputCore.decide_handleRawKey,
# which says whether a key was typed by him or injected by software (the agent); on 2024.x every key counts as his.

import collections
import ctypes
import json
import os
import threading
import time
from ctypes import wintypes

import addonHandler
import api
import buildVersion
import config
import controlTypes
import core
import globalPluginHandler
import globalVars
import inputCore
import queueHandler
import speech
import winUser
from logHandler import log
from speech.commands import CallbackCommand, PitchCommand

try:
	from speech.commands import RateCommand
except ImportError:
	RateCommand = None

try:
	from speech.commands import VolumeCommand
except ImportError:
	VolumeCommand = None

try:
	from speech import extensions as _speechExt
except ImportError:  # NVDA older than 2023.x
	_speechExt = None

HEARTBEAT_TIMEOUT = 5.0  # s without {"t":"hb"} while busy -> busy ends
MAX_BUSY = 180.0  # s; busy never lasts longer
RETRY_EVERY = 2.0  # s between connection attempts
POLL_EVERY = 0.02  # s; the pipe is polled (PeekNamedPipe), so reading never blocks writing
USER_CANCEL_WINDOW = 1.0  # s; a speech cancel this soon after one of his keys was caused by him
RESPEAK_DELAY_MS = 150  # coalesces a burst of NVDA cancels (new window: foreground + focus events)
CTRL_KEYS = (0x11, 0xA2, 0xA3)  # VK_CONTROL, VK_LCONTROL, VK_RCONTROL: push-to-talk and "stop speaking"
# NVDA's own speech settings changed by voice (nvdaSet): never so low or so far in one step that he could be left
# with a voice he cannot understand. Values are NVDA's 0-100 scale.
NVDA_MIN = {"rate": 10, "volume": 20, "pitch": 10}
NVDA_MAX = {"rate": 100, "volume": 100, "pitch": 90}
NVDA_MAX_STEP = 40
IGNORED_KEYS = (0xE8, 0xFF)  # unassigned / unknown: injected by the app itself to take the foreground, never his

DEFAULT_SETTINGS = {
	"voice": "pitch",  # "pitch": the assistant speaks with a lower pitch; "same": NVDA's normal voice
	"pitchOffset": -12,  # added to his configured pitch (NVDA's 0-100 scale), only for the assistant's lines
	"rateOffset": 0,  # added to his configured rate (clamped -40..40), only for the assistant's lines
	"volumeOffset": 0,  # added to his configured volume (clamped -50..0), only for the assistant's lines
	"announceFocus": True,  # after busy, announce the focus once if it changed during busy
	"countInjectedKeys": False,  # tests only: an injected key counts as his (SendInput in self-tests)
}


def _addonVersion():
	try:
		return addonHandler.getCodeAddon().manifest["version"]
	except Exception:
		return "?"


# ---------------------------------------------------------------------------------------------- Win32 (own WinDLL:
# setting argtypes here must not change the shared ctypes.windll.kernel32 function objects NVDA uses)
_k32 = ctypes.WinDLL("kernel32", use_last_error=True)
_adv = ctypes.WinDLL("advapi32", use_last_error=True)
_HANDLE = wintypes.HANDLE
_INVALID_HANDLE = _HANDLE(-1).value
_k32.CreateFileW.argtypes = [
	wintypes.LPCWSTR,
	wintypes.DWORD,
	wintypes.DWORD,
	ctypes.c_void_p,
	wintypes.DWORD,
	wintypes.DWORD,
	_HANDLE,
]
_k32.CreateFileW.restype = _HANDLE
_k32.PeekNamedPipe.argtypes = [
	_HANDLE,
	ctypes.c_void_p,
	wintypes.DWORD,
	ctypes.POINTER(wintypes.DWORD),
	ctypes.POINTER(wintypes.DWORD),
	ctypes.POINTER(wintypes.DWORD),
]
_k32.PeekNamedPipe.restype = wintypes.BOOL
_k32.ReadFile.argtypes = [_HANDLE, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
_k32.ReadFile.restype = wintypes.BOOL
_k32.WriteFile.argtypes = [_HANDLE, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
_k32.WriteFile.restype = wintypes.BOOL
_k32.CloseHandle.argtypes = [_HANDLE]
_k32.CloseHandle.restype = wintypes.BOOL
_k32.GetNamedPipeServerProcessId.argtypes = [_HANDLE, ctypes.POINTER(wintypes.ULONG)]
_k32.GetNamedPipeServerProcessId.restype = wintypes.BOOL
_k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
_k32.OpenProcess.restype = _HANDLE
_k32.QueryFullProcessImageNameW.argtypes = [_HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
_k32.QueryFullProcessImageNameW.restype = wintypes.BOOL
_adv.GetUserNameW.argtypes = [wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD)]
_adv.GetUserNameW.restype = wintypes.BOOL

GENERIC_READ = 0x80000000
GENERIC_WRITE = 0x40000000
OPEN_EXISTING = 3
PROCESS_QUERY_LIMITED_INFORMATION = 0x1000


def _userName():
	size = wintypes.DWORD(257)
	buf = ctypes.create_unicode_buffer(size.value)
	if _adv.GetUserNameW(buf, ctypes.byref(size)):
		return buf.value
	return os.environ.get("USERNAME", "")


def pipePath():
	# Same name as NvdaBridge.PipeName in the app: the user name with path separators removed.
	name = _userName().replace("\\", "_").replace("/", "_")
	return "\\\\.\\pipe\\pomoshnik-nvda-" + name


def _serverIsPomoshnik(handle):
	"""Only the Pomoshnik app may drive this add-on (the pipe is also ACL'd to this user by the app)."""
	pid = wintypes.ULONG()
	if not _k32.GetNamedPipeServerProcessId(handle, ctypes.byref(pid)):
		return False
	proc = _k32.OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, False, pid.value)
	if not proc:
		return False
	try:
		size = wintypes.DWORD(1024)
		buf = ctypes.create_unicode_buffer(size.value)
		if not _k32.QueryFullProcessImageNameW(proc, 0, buf, ctypes.byref(size)):
			return False
		return os.path.basename(buf.value).lower() == "pomoshnik.exe"
	finally:
		_k32.CloseHandle(proc)


class _DoneCommand(CallbackCommand):
	"""Ends each of our sequences: reports `done` to the app, and marks the sequence as ours for the busy filter."""


class _PipeClient(threading.Thread):
	"""Background thread: connect, poll for incoming lines, write queued outgoing lines, run the busy watchdog."""

	def __init__(self, plugin):
		super().__init__(name="pomoshnikBridge", daemon=True)
		self._plugin = plugin
		self._stop = threading.Event()
		self._out = collections.deque()
		self.connected = False

	def stop(self):
		self._stop.set()

	def send(self, obj):
		if self.connected:
			self._out.append((json.dumps(obj, ensure_ascii=False) + "\n").encode("utf-8"))

	def run(self):
		path = pipePath()
		log.info("Pomoshnik bridge: add-on %s on NVDA %s, pipe %s" % (_addonVersion(), buildVersion.version, path))
		refusedLogged = False
		while not self._stop.is_set():
			self._plugin._watchdog()
			handle = _k32.CreateFileW(path, GENERIC_READ | GENERIC_WRITE, 0, None, OPEN_EXISTING, 0, None)
			if handle == _INVALID_HANDLE or not handle:
				self._stop.wait(RETRY_EVERY)
				continue
			if not _serverIsPomoshnik(handle):
				if not refusedLogged:
					log.warning("Pomoshnik bridge: the pipe is not served by Pomoshnik.exe; not connecting")
					refusedLogged = True
				_k32.CloseHandle(handle)
				self._stop.wait(RETRY_EVERY)
				continue
			try:
				self._serve(handle)
			except Exception:
				log.exception("Pomoshnik bridge: pipe error")
			finally:
				_k32.CloseHandle(handle)
				was = self.connected
				self.connected = False
				self._out.clear()
				if was:
					self._plugin._onDisconnected()
			self._stop.wait(RETRY_EVERY)

	def _serve(self, handle):
		self.connected = True
		self._out.clear()
		self.send({"t": "hello", "nvda": buildVersion.version, "addon": _addonVersion()})
		log.info("Pomoshnik bridge: connected to the app")
		buf = b""
		avail = wintypes.DWORD()
		count = wintypes.DWORD()
		while not self._stop.is_set():
			while self._out:
				data = self._out.popleft()
				if not _k32.WriteFile(handle, data, len(data), ctypes.byref(count), None):
					return
			if not _k32.PeekNamedPipe(handle, None, 0, None, ctypes.byref(avail), None):
				return  # broken pipe: the app exited or crashed
			if avail.value:
				chunk = ctypes.create_string_buffer(avail.value)
				if not _k32.ReadFile(handle, chunk, avail.value, ctypes.byref(count), None):
					return
				buf += chunk.raw[: count.value]
				while b"\n" in buf:
					line, buf = buf.split(b"\n", 1)
					line = line.strip()
					if line:
						try:
							self._plugin._onMessage(json.loads(line.decode("utf-8")))
						except Exception:
							log.exception("Pomoshnik bridge: bad message")
				continue
			self._plugin._watchdog()
			self._stop.wait(POLL_EVERY)


class GlobalPlugin(globalPluginHandler.GlobalPlugin):
	def __init__(self, *args, **kwargs):
		super().__init__(*args, **kwargs)
		self._io = None
		if getattr(globalVars.appArgs, "secure", False):
			return  # secure screens (sign-in, UAC): never
		if _speechExt is None or not hasattr(_speechExt, "filter_speechSequence") or not hasattr(
			_speechExt,
			"pre_speechCanceled",
		):
			# Too old: stay off; the app keeps using nvdaControllerClient.dll.
			log.warning("Pomoshnik bridge: NVDA %s has no speech filter (needs 2024.2); disabled" % buildVersion.version)
			return
		self._lock = threading.Lock()
		self._settings = dict(DEFAULT_SETTINGS)
		self._busy = False  # never persisted: an NVDA restart starts with busy off
		self._busyGen = 0
		self._busySince = 0.0
		self._lastHb = 0.0
		self._focusAtStart = None
		self._fgAtStart = None
		self._ours = False  # True while we call speech.speak (the filter runs synchronously inside it)
		self._pending = collections.OrderedDict()  # id -> text: our lines not yet spoken to the end
		self._appCancelling = False
		self._respeakQueued = False
		self._lastUserKeyAt = 0.0
		self._pitchWarned = False
		self._rateWarned = False
		_speechExt.filter_speechSequence.register(self._filter)
		_speechExt.pre_speechCanceled.register(self._onSpeechCancel)
		self._rawKeys = getattr(inputCore, "decide_handleRawKey", None)
		if self._rawKeys is not None:
			self._rawKeys.register(self._onRawKey)
		inputCore.decide_executeGesture.register(self._onGesture)
		self._io = _PipeClient(self)
		self._io.start()

	def terminate(self):
		if self._io is not None:
			self._io.stop()
			self._endBusy("NVDA is exiting", announce=False)
			_speechExt.filter_speechSequence.unregister(self._filter)
			_speechExt.pre_speechCanceled.unregister(self._onSpeechCancel)
			if self._rawKeys is not None:
				self._rawKeys.unregister(self._onRawKey)
			inputCore.decide_executeGesture.unregister(self._onGesture)
			self._io = None
		super().terminate()

	# ------------------------------------------------------------------------------------------- messages from the app

	def _send(self, obj):
		if self._io is not None:
			self._io.send(obj)

	def _onMessage(self, msg):
		"""Pipe thread. Speech and busy transitions go to NVDA's main thread in FIFO order; hb and config apply live."""
		t = msg.get("t")
		if t == "hb":
			with self._lock:
				self._lastHb = time.monotonic()
		elif t == "busy":
			if msg.get("on"):
				with self._lock:
					self._busyGen += 1
					gen = self._busyGen
					self._lastHb = time.monotonic()
				queueHandler.queueFunction(queueHandler.eventQueue, self._startBusy, gen)
			else:
				with self._lock:
					self._busyGen += 1
					gen = self._busyGen
				queueHandler.queueFunction(
					queueHandler.eventQueue,
					self._endBusyQueued,
					gen,
					"the app finished its turn",
				)
		elif t == "speak":
			queueHandler.queueFunction(
				queueHandler.eventQueue,
				self._speak,
				int(msg.get("id", 0)),
				str(msg.get("text", "")),
				bool(msg.get("interrupt", False)),
			)
		elif t == "cancel":
			queueHandler.queueFunction(queueHandler.eventQueue, self._cancelOurs)
		elif t == "config":
			with self._lock:
				for key in DEFAULT_SETTINGS:
					if key in msg:
						self._settings[key] = msg[key]
				snapshot = dict(self._settings)
			log.info("Pomoshnik bridge: settings %r" % snapshot)
		elif t in ("nvdaGet", "nvdaSet", "nvdaSpeech"):
			queueHandler.queueFunction(queueHandler.eventQueue, self._handleNvdaSpeech, msg)
		elif t == "getFocus":
			queueHandler.queueFunction(queueHandler.eventQueue, self._handleGetFocus, str(msg.get("reqId", "")))

	def _onDisconnected(self):
		log.info("Pomoshnik bridge: the app disconnected")
		self._endBusy("the app disconnected")
		with self._lock:
			self._pending.clear()

	# ----------------------------------------------------------------------------------------------------------- busy

	def _startBusy(self, gen):
		with self._lock:
			if gen != self._busyGen:
				return
			wasBusy = self._busy
		focus = None
		fg = None
		if not wasBusy:
			focus = api.getFocusObject()
			fg = api.getForegroundObject()
		now = time.monotonic()
		with self._lock:
			if gen != self._busyGen:
				return
			if not self._busy:
				self._focusAtStart = focus
				self._fgAtStart = fg
			self._busySince = now
			self._lastHb = now
			self._busy = True
		if not wasBusy:
			log.info("Pomoshnik bridge: busy on (NVDA's own speech is held back)")

	def _endBusyQueued(self, gen, reason):
		"""Main thread (FIFO after _startBusy / _speak). Ignored if a newer busy transition superseded it."""
		with self._lock:
			if gen != self._busyGen or not self._busy:
				return
			self._busy = False
		log.info("Pomoshnik bridge: busy off (%s)" % reason)
		queueHandler.queueFunction(queueHandler.eventQueue, self._announceFocusIfChanged)

	def _endBusy(self, reason, announce=True):
		"""Any thread (emergency exits: disconnect, watchdog, userKey, terminate). NVDA's own speech is back at once."""
		with self._lock:
			self._busyGen += 1
			wasBusy = self._busy
			self._busy = False
			if not announce:
				self._focusAtStart = self._fgAtStart = None
		if not wasBusy:
			return
		log.info("Pomoshnik bridge: busy off (%s)" % reason)
		if announce:
			queueHandler.queueFunction(queueHandler.eventQueue, self._announceFocusIfChanged)

	def _watchdog(self):
		with self._lock:
			if not self._busy:
				return
			now = time.monotonic()
			if now - self._lastHb > HEARTBEAT_TIMEOUT:
				reason = "no heartbeat for %d s" % HEARTBEAT_TIMEOUT
			elif now - self._busySince > MAX_BUSY:
				reason = "busy for %d s" % MAX_BUSY
			else:
				return
		self._endBusy(reason)

	def _announceFocusIfChanged(self):
		with self._lock:
			startFocus, startFg = self._focusAtStart, self._fgAtStart
			self._focusAtStart = self._fgAtStart = None
			busy = self._busy
			announce = self._settings.get("announceFocus", True)
		if busy or startFocus is None or not announce:
			return
		focus = api.getFocusObject()
		fg = api.getForegroundObject()
		try:
			if focus is None or focus == startFocus:
				return
			# A window that is still opening (or just closed) leaves a dead focus object behind ("unknown"):
			# say nothing then; NVDA announces the new window itself when it gets the focus (busy is off now).
			if focus.role == controlTypes.Role.UNKNOWN or not winUser.isWindow(focus.windowHandle):
				log.info("Pomoshnik bridge: the focus is changing; NVDA will announce it itself")
				return
			fgChanged = fg is not None and fg != startFg and fg != focus and winUser.isWindow(fg.windowHandle)
		except Exception:
			fgChanged = False
		log.info("Pomoshnik bridge: the focus changed during busy; announcing it once")
		try:
			if fgChanged:
				speech.speakObject(fg, reason=controlTypes.OutputReason.FOCUS)
			focus.reportFocus()
		except Exception:
			log.exception("Pomoshnik bridge: could not announce the focus")

	# ------------------------------------------------------------------------------------------------------ our speech

	def _filter(self, speechSequence):
		"""Main thread, inside speech.speak: while busy, only our own sequences pass."""
		if not self._busy or self._ours:
			return speechSequence
		seq = speechSequence if isinstance(speechSequence, list) else list(speechSequence)
		for item in seq:
			if isinstance(item, _DoneCommand):
				return seq
		if log.isEnabledFor(log.IO):
			log.io("Pomoshnik bridge: suppressed %r" % seq)
		return []

	def _speak(self, lineId, text, interrupt):
		if interrupt:
			self._cancelOurs()
		if not text:
			self._send({"t": "done", "id": lineId})
			return
		with self._lock:
			self._pending[lineId] = text
		self._speakNow(lineId, text)
		try:
			import braille

			handler = braille.handler
			if handler is not None and handler.display is not None and handler.display.name != "noBraille":
				handler.message(text)
		except Exception:
			log.debugWarning("Pomoshnik bridge: braille message failed", exc_info=True)

	def _speakNow(self, lineId, text):
		seq = []
		pitch = self._pitchOffset()
		rate = self._rateOffset()
		volume = self._volumeOffset()
		if pitch:
			seq.append(PitchCommand(offset=pitch))
		if rate:
			seq.append(RateCommand(offset=rate))
		if volume:
			seq.append(VolumeCommand(offset=volume))
		seq.append(text)
		if volume:
			seq.append(VolumeCommand())
		if rate:
			seq.append(RateCommand())
		if pitch:
			seq.append(PitchCommand())
		seq.append(_DoneCommand(lambda: self._onDone(lineId), name="pomoshnik-done-%d" % lineId))
		self._ours = True
		try:
			speech.speak(seq)
		finally:
			self._ours = False

	def _pitchOffset(self):
		with self._lock:
			voice = self._settings.get("voice")
			rawOffset = self._settings.get("pitchOffset", DEFAULT_SETTINGS["pitchOffset"])
		if voice != "pitch":
			return 0
		try:
			offset = int(rawOffset)
		except (TypeError, ValueError):
			offset = DEFAULT_SETTINGS["pitchOffset"]
		offset = max(-40, min(40, offset))
		if not offset:
			return 0
		try:
			import synthDriverHandler

			synth = synthDriverHandler.getSynth()
			if synth is not None and PitchCommand not in synth.supportedCommands:
				if not self._pitchWarned:
					self._pitchWarned = True
					log.info("Pomoshnik bridge: synth %s cannot change pitch; using its normal voice" % synth.name)
				return 0
		except Exception:
			pass
		return offset

	def _rateOffset(self):
		if RateCommand is None:
			return 0
		with self._lock:
			rawOffset = self._settings.get("rateOffset", DEFAULT_SETTINGS["rateOffset"])
		try:
			offset = int(rawOffset)
		except (TypeError, ValueError):
			offset = DEFAULT_SETTINGS["rateOffset"]
		offset = max(-40, min(40, offset))
		if not offset:
			return 0
		try:
			import synthDriverHandler

			synth = synthDriverHandler.getSynth()
			if synth is not None and RateCommand not in synth.supportedCommands:
				if not self._rateWarned:
					self._rateWarned = True
					log.info("Pomoshnik bridge: synth %s cannot change rate; using its normal rate" % synth.name)
				return 0
		except Exception:
			pass
		return offset

	def _volumeOffset(self):
		if VolumeCommand is None:
			return 0
		with self._lock:
			rawOffset = self._settings.get("volumeOffset", 0)
		try:
			offset = max(-50, min(0, int(rawOffset)))
		except (TypeError, ValueError):
			return 0
		if not offset:
			return 0
		try:
			import synthDriverHandler

			synth = synthDriverHandler.getSynth()
			if synth is not None and VolumeCommand not in synth.supportedCommands:
				return 0
		except Exception:
			pass
		return offset

	def _onDone(self, lineId):
		with self._lock:
			existed = self._pending.pop(lineId, None) is not None
		if existed:
			self._send({"t": "done", "id": lineId})

	def _cancelOurs(self):
		"""The app asked to stop (or to interrupt): drop our lines and stop speech, without reporting `cancelled`."""
		with self._lock:
			self._pending.clear()
		self._appCancelling = True
		try:
			speech.cancelSpeech()
		finally:
			self._appCancelling = False

	def _onSpeechCancel(self):
		"""pre_speechCanceled (main thread): NVDA is about to cancel all speech."""
		with self._lock:
			hasPending = bool(self._pending)
		if self._appCancelling or not hasPending:
			return
		byUser = time.monotonic() - self._lastUserKeyAt < USER_CANCEL_WINDOW
		if self._busy and not byUser:
			# NVDA cancelled by itself (a new window, a focus change, a key typed by the agent): the reply must not be
			# lost, so our unfinished lines are said again once the burst of events is over.
			if not self._respeakQueued:
				self._respeakQueued = True
				core.callLater(RESPEAK_DELAY_MS, self._respeak)
			return
		# He stopped it (Ctrl), or NVDA cancelled outside busy: our lines are gone.
		with self._lock:
			self._pending.clear()
		self._send({"t": "cancelled"})

	def _respeak(self):
		self._respeakQueued = False
		with self._lock:
			items = list(self._pending.items())
		if not items:
			return
		log.info("Pomoshnik bridge: NVDA cancelled speech during busy; saying %d line(s) again" % len(items))
		for lineId, text in items:
			self._speakNow(lineId, text)

	# -------------------------------------------------------------------------------------- NVDA speech & focus queries

	def _handleNvdaSpeech(self, msg):
		"""Main thread: nvdaGet / nvdaSet (and the older nvdaSpeech). Reads NVDA's own speech settings for the current
		synth and, for nvdaSet, changes rate / volume / pitch / rateBoost live and in config.conf["speech"][synth.name],
		then saves NVDA's configuration. Absolute values ("rate") or steps ("rateDelta"); bounds: NVDA_MIN..NVDA_MAX and
		at most NVDA_MAX_STEP points per request, so a voice command can never make NVDA unusable."""
		reqId = str(msg.get("reqId", ""))
		state = {"t": "nvdaSpeechState", "reqId": reqId, "synth": "", "voice": "", "changed": []}
		try:
			import synthDriverHandler

			synth = synthDriverHandler.getSynth()
			if synth is not None:
				state["synth"] = str(getattr(synth, "name", "") or "")
				state["voice"] = str(getattr(synth, "voice", "") or "")

				def _supports(setting):
					fn = getattr(synth, "isSupported", None)
					if callable(fn):
						try:
							return bool(fn(setting))
						except Exception:
							return False
					return hasattr(synth, setting)

				def _save(setting, value):
					try:
						config.conf["speech"][synth.name][setting] = value
					except Exception:
						log.debugWarning("Pomoshnik bridge: could not save NVDA %s to config" % setting, exc_info=True)

				for setting in ("rate", "volume", "pitch"):
					if not _supports(setting):
						state[setting] = None
						continue
					try:
						cur = int(getattr(synth, setting, 50))
						new = None
						if msg.get(setting) is not None:
							new = int(msg[setting])
						elif msg.get(setting + "Delta") is not None:
							new = cur + int(msg[setting + "Delta"])
						if new is not None:
							new = max(cur - NVDA_MAX_STEP, min(cur + NVDA_MAX_STEP, new))
							new = max(NVDA_MIN[setting], min(NVDA_MAX[setting], new))
							if new != cur:
								setattr(synth, setting, new)
								_save(setting, new)
								state["changed"].append(setting)
						state[setting] = int(getattr(synth, setting, cur))
					except Exception:
						log.exception("Pomoshnik bridge: failed to adjust NVDA %s" % setting)
						state[setting] = None
				if _supports("rateBoost"):
					try:
						if msg.get("rateBoost") is not None:
							boost = bool(msg["rateBoost"])
							if boost != bool(getattr(synth, "rateBoost", False)):
								synth.rateBoost = boost
								_save("rateBoost", boost)
								state["changed"].append("rateBoost")
						state["rateBoost"] = bool(getattr(synth, "rateBoost", False))
					except Exception:
						log.exception("Pomoshnik bridge: failed to adjust NVDA rate boost")
						state["rateBoost"] = None
				else:
					state["rateBoost"] = None
				if state["changed"]:
					log.info("Pomoshnik bridge: NVDA speech settings changed by voice: %r" % {k: state.get(k) for k in state["changed"]})
					try:
						config.conf.save()
					except Exception:
						log.debugWarning("Pomoshnik bridge: could not save NVDA configuration", exc_info=True)
		except Exception:
			log.exception("Pomoshnik bridge: nvdaGet/nvdaSet failed")
		self._send(state)

	def _handleGetFocus(self, reqId):
		"""Main thread: report current foreground window and focus object to the app."""
		window = ""
		name = ""
		role = ""
		try:
			fg = api.getForegroundObject()
			focus = api.getFocusObject()
			window = str(getattr(fg, "name", "") or "")
			name = str(getattr(focus, "name", "") or "")
			if focus is not None:
				r = getattr(focus, "role", None)
				if r is not None and hasattr(r, "displayString"):
					role = str(r.displayString or "")
		except Exception:
			log.exception("Pomoshnik bridge: getFocus failed")
		self._send({
			"t": "focus",
			"reqId": reqId,
			"window": window[:200],
			"name": name[:200],
			"role": role[:60],
		})

	# ----------------------------------------------------------------------------------------------------- his keys

	def _onRawKey(self, vkCode=0, pressed=True, injected=False, **kwargs):
		"""NVDA 2025.1+, keyboard hook thread: must return at once, and always lets the key through."""
		try:
			if pressed and (not injected or self._settings.get("countInjectedKeys")):
				self._userKey(vkCode, injected)
		except Exception:
			log.exception("Pomoshnik bridge: key handler failed")
		return True

	def _onGesture(self, gesture=None, **kwargs):
		"""Every executed gesture; never blocks it. Keyboard gestures are handled by _onRawKey when it exists."""
		try:
			import keyboardHandler

			if isinstance(gesture, keyboardHandler.KeyboardInputGesture):
				if self._rawKeys is None:  # NVDA 2024.x: cannot tell his keys from injected ones
					self._userKey(gesture.vkCode)
			elif gesture is not None:
				self._userKey(None)  # a braille display key or a touch gesture: his
		except Exception:
			log.exception("Pomoshnik bridge: gesture handler failed")
		return True

	def _userKey(self, vkCode, injected=False):
		if vkCode in IGNORED_KEYS:
			return
		self._lastUserKeyAt = time.monotonic()
		if vkCode in CTRL_KEYS or not self._busy:
			return
		# Any other key during busy: he is taking over. NVDA talks again at once, our reply stops, the app is told.
		self._endBusy(
			"he pressed a key: vk 0x%02X%s" % (vkCode or 0, ", injected" if injected else ""),
			announce=False,
		)
		self._send({"t": "userKey"})
		queueHandler.queueFunction(queueHandler.eventQueue, self._dropOursForUser, _immediate=True)

	def _dropOursForUser(self):
		# Queued before the key's own script, so NVDA's answer to his key is not cut off.
		with self._lock:
			hasPending = bool(self._pending)
		if hasPending:
			self._cancelOurs()
