"""Opt-in local vision provider and hard-deadline, single-flight policy calls."""
from __future__ import annotations

import base64
import http.client
import json
import queue
import threading
import time
from urllib.parse import urlsplit


class ProviderError(RuntimeError):
    pass


MAX_RESPONSE = 65536
MAX_MODEL_TEXT = 8192
MAX_IMAGE = 2 * 1024 * 1024


def _object(props, required=None):
    return {"type":"object","properties":props,"required":list(props) if required is None else required,
            "additionalProperties":False}


def _nullable(value):
    return {"anyOf":[value,{"type":"null"}]}


def _action(kind, **fields):
    return _object({"kind":{"type":"string","const":kind},
                    **{name:{"type":"number"} for name in fields}})


# Constrain local decoding, but keep the Core parser and all the checks as the
# final authority. See llama.cpp server README (schema-constrained response_format).
_TEXT={"type":"string"}
_INT={"type":"integer"}
_EVIDENCE={"type":"array","items":_INT,"minItems":1,"maxItems":8}
_LEARN_COMMON={"id":_TEXT,"base_version":_INT,"evidence":_EVIDENCE}
_LEARN_BODY={"title":_TEXT,"trigger":_TEXT,"steps":{"type":"array","items":_TEXT,"minItems":1,"maxItems":4}}
DECISION_SCHEMA=_object({
    "seen":{"type":"string","minLength":1,"maxLength":360},
    "action":{"anyOf":[_action("gehen",distance_m=None),_action("drehen",degrees=None),
                       _action("schauen",yaw_deg=None,pitch_deg=None),_action("interagieren"),{"type":"null"}]},
    "recall":_nullable(_TEXT),"use":_nullable(_TEXT),
    "learn":{"anyOf":[_object({"op":{"type":"string","const":"create"},**_LEARN_COMMON,**_LEARN_BODY}),
                      _object({"op":{"type":"string","const":"revise"},**_LEARN_COMMON,**_LEARN_BODY}),
                      _object({"op":{"type":"string","const":"retire"},**_LEARN_COMMON,"reason":_TEXT}),
                      {"type":"null"}]},
}, required=["seen","action"])


class LocalVisionProvider:
    """OpenAI-compatible HTTP, literal loopback only. No proxy, redirects or API key."""
    def __init__(self, endpoint: str, model: str, max_tokens: int = 384):
        url = urlsplit(endpoint)
        if (url.scheme != "http" or url.hostname not in ("127.0.0.1", "::1") or
                url.port is None or url.username is not None or url.password is not None or
                url.path != "/v1/chat/completions" or url.query or url.fragment):
            raise ValueError("use a literal loopback HTTP /v1/chat/completions endpoint")
        if not isinstance(model, str) or not model.strip() or len(model) > 160:
            raise ValueError("explicit local model identifier required")
        if type(max_tokens) is not int or not 64 <= max_tokens <= 768:
            raise ValueError("max_tokens must be 64..768")
        self.host, self.port, self.path = url.hostname, url.port, url.path
        self.model = model
        self.max_tokens = max_tokens

    def complete(self, system: str, context: str, png: bytes, timeout: float) -> str:
        if not 0 < len(png) <= MAX_IMAGE:
            raise ProviderError("invalid bounded image")
        schema = DECISION_SCHEMA
        try:
            reflection = json.loads(context).get("mode") == "reflection"
        except (ValueError,TypeError,AttributeError):
            reflection = False
        if reflection:
            schema = {**DECISION_SCHEMA, "properties":{
                **DECISION_SCHEMA["properties"],"action":{"type":"null"}}}
        data = {
            "model": self.model,
            "messages": [
                {"role":"system","content":system},
                {"role":"user","content":[
                    {"type":"text","text":context},
                    {"type":"image_url","image_url":{"url":"data:image/png;base64," +
                                                    base64.b64encode(png).decode("ascii")}}]},
            ],
            "max_tokens": self.max_tokens, "temperature": 0.3, "stream": False,
            "response_format": {"type":"json_object","schema":schema},
            "chat_template_kwargs": {"enable_thinking": False},
        }
        conn = http.client.HTTPConnection(self.host, self.port, timeout=max(0.1, timeout))
        try:
            conn.request("POST", self.path, json.dumps(data, ensure_ascii=True).encode("utf-8"),
                         {"Content-Type":"application/json"})
            res = conn.getresponse()
            if res.status != 200:
                raise ProviderError(f"local provider HTTP {res.status}")
            raw = res.read(MAX_RESPONSE + 1)
            if len(raw) > MAX_RESPONSE:
                raise ProviderError("oversized provider response")
            obj = json.loads(raw.decode("utf-8", "strict"))
            choices = obj["choices"]
            if not isinstance(choices, list) or len(choices) != 1:
                raise ProviderError("invalid provider choices")
            choice = choices[0]
            if choice.get("finish_reason") != "stop":
                raise ProviderError("provider output not complete")
            msg = choice["message"]
            if msg.get("role") != "assistant" or msg.get("tool_calls"):
                raise ProviderError("provider returned a foreign role/tool call")
            text = msg.get("content")
            if not isinstance(text, str) or not 0 < len(text.encode("utf-8")) <= MAX_MODEL_TEXT:
                raise ProviderError("invalid provider message size")
            return text
        except ProviderError:
            raise
        except (OSError, ValueError, KeyError, TypeError, http.client.HTTPException) as exc:
            raise ProviderError("local provider unavailable or malformed response") from exc
        finally:
            conn.close()


class SingleFlight:
    """Enforce an actual wall deadline even for a slow/trickling provider.

    A timed-out worker may finish later, but it never writes memory or proposes
    a motor action. No next worker starts until the old worker has left.
    """
    def __init__(self, provider):
        self.provider = provider
        self._lock = threading.Lock()
        self._busy = False

    def call(self, system: str, context: str, png: bytes, budget: float) -> str:
        if budget <= 0:
            raise ProviderError("no decision budget")
        with self._lock:
            if self._busy:
                raise ProviderError("previous model request still running")
            self._busy = True
        result = queue.Queue(maxsize=1)
        deadline = time.monotonic() + budget

        def run():
            try:
                reply = self.provider.complete(system, context, png, budget)
                result.put_nowait((True, reply))
            except ProviderError as exc:
                result.put_nowait((False, str(exc)))
            except Exception:
                result.put_nowait((False, "model provider failed"))
            finally:
                with self._lock:
                    self._busy = False

        worker = threading.Thread(target=run, daemon=True, name="kakapo-local-vision")
        try:
            worker.start()
        except BaseException:
            with self._lock:
                self._busy = False
            raise
        try:
            ok, reply = result.get(timeout=max(0, deadline - time.monotonic()))
        except queue.Empty:
            raise ProviderError("model deadline exceeded") from None
        if time.monotonic() >= deadline:
            raise ProviderError("model deadline exceeded")
        if not ok:
            raise ProviderError(reply)
        if not isinstance(reply, str) or not 0 < len(reply.encode("utf-8")) <= MAX_MODEL_TEXT:
            raise ProviderError("malformed model text")
        return reply
