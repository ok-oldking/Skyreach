"""Offline x64 smoke test. Load libobs in this process with synthetic scenes and a fake vendor registry."""
import ctypes as c
import os
from pathlib import Path
import sys

folder = Path(sys.argv[1]).resolve()
search = os.add_dll_directory(str(folder))
obs = c.CDLL(str(folder / "obs.dll"))
plugin = c.CDLL(str(Path(__file__).resolve().parents[2] / ".cache/obs-scale/skyreach-scale.dll"))
ptr, string, integer = c.c_void_p, c.c_char_p, c.c_int64


def api(name, result, *args):
    func = getattr(obs, name)
    func.argtypes = args
    func.restype = result
    return func


set_data = api("calldata_set_data", None, ptr, string, ptr, c.c_size_t)
get_data = api("calldata_get_data", c.c_bool, ptr, string, ptr, c.c_size_t)
add = api("proc_handler_add", None, ptr, string, ptr, ptr)
new_data = api("obs_data_create", ptr)
set_text = api("obs_data_set_string", None, ptr, string, string)
get_text = api("obs_data_get_string", string, ptr, string)
release = api("obs_data_release", None, ptr)
create = api("obs_scene_create", ptr, string)
release_scene = api("obs_scene_release", None, ptr)
insert = api("obs_scene_add", ptr, ptr, ptr)
source = api("obs_scene_get_source", ptr, ptr)
callback = c.CFUNCTYPE(None, ptr, ptr, ptr)
registered = []
handlers = []


def register(handler, signature, key, value):
    @c.CFUNCTYPE(None, ptr, ptr)
    def respond(_, data):
        if b"vendor_request_register" in signature:
            address = ptr()
            if get_data(data, b"callback", c.byref(address), c.sizeof(address)):
                registered.append(callback(ptr.from_address(address.value).value))
        if b"vendor_request_unregister" in signature:
            registered.clear()
        set_data(data, key, c.byref(value), c.sizeof(value))

    handlers.append(respond)
    add(handler, signature, respond, None)


def request(item=0, mode=b""):
    args, reply = new_data(), new_data()
    try:
        set_text(args, b"scene", b"sample")
        set_text(args, b"source", b"child")
        set_text(args, b"filter", mode)
        api("obs_data_set_int", None, ptr, string, integer)(args, b"itemId", item)
        registered[0](args, reply, None)
        return get_text(reply, b"error") or get_text(reply, b"filter")
    finally:
        release(args)
        release(reply)


if not api("obs_startup", c.c_bool, string, string, ptr)(b"en-US", None, None):
    raise RuntimeError("libobs startup failed")
ph = api("proc_handler_create", ptr)()
try:
    register(api("obs_get_proc_handler", ptr)(), b"void obs_websocket_api_get_ph(out ptr ph)", b"ph", ptr(ph))
    register(ph, b"void vendor_register(string name, out ptr vendor)", b"vendor", ptr(1))
    register(ph, b"void vendor_request_register(ptr vendor, string type, ptr callback, out bool success)", b"success", c.c_bool(True))
    register(ph, b"void vendor_request_unregister(ptr vendor, string type, out bool success)", b"success", c.c_bool(True))
    plugin.obs_module_post_load()
    assert len(registered) == 1
    scene, child = create(b"sample"), create(b"child")
    try:
        assert scene and child
        first = insert(scene, source(child))
        assert first
        item = api("obs_sceneitem_get_id", integer, ptr)(first)
        assert request() == b"disabled"
        assert request(item, b"lanczos") == b"lanczos"
        assert api("obs_sceneitem_get_scale_filter", c.c_int, ptr)(first) == 4
        assert insert(scene, source(child))
        assert request() == b"ambiguous"
        assert request(item) == b"lanczos"
        assert request(item + 100) == b"missing"
    finally:
        release_scene(scene)
        release_scene(child)
    plugin.obs_module_unload()
    assert not registered
finally:
    api("proc_handler_destroy", None, ptr)(ph)
    api("obs_shutdown", None)()
print("Offline OBS bridge check passed")
