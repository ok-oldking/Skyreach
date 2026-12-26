// Optional OBS 33 x64 module. Only the small public libobs C ABI used here is imported.
// obs-websocket's vendor registration API is implemented via its published proc handler.
#include <cstdint>
#include <cstring>
#include <iterator>

using Handle = void *;
using Id = int64_t;
struct Data {
    uint8_t *stack;
    size_t size, capacity;
    bool fixed;
};
extern "C" {
__declspec(dllimport) void bfree(void *);
__declspec(dllimport) Handle obs_get_proc_handler();
__declspec(dllimport) bool proc_handler_call(Handle, const char *, Data *);
__declspec(dllimport) void calldata_set_data(Data *, const char *, const void *, size_t);
__declspec(dllimport) bool calldata_get_data(const Data *, const char *, void *, size_t);
__declspec(dllimport) Handle obs_get_source_by_name(const char *);
__declspec(dllimport) void obs_source_release(Handle);
__declspec(dllimport) const char *obs_source_get_name(Handle);
__declspec(dllimport) Handle obs_scene_from_source(Handle);
__declspec(dllimport) void obs_scene_atomic_update(Handle, void (*)(Handle, void *), void *);
__declspec(dllimport) void obs_scene_enum_items(Handle, bool (*)(Handle, Handle, void *), void *);
__declspec(dllimport) Handle obs_sceneitem_get_source(Handle);
__declspec(dllimport) Id obs_sceneitem_get_id(Handle);
__declspec(dllimport) int obs_sceneitem_get_scale_filter(Handle);
__declspec(dllimport) void obs_sceneitem_set_scale_filter(Handle, int);
__declspec(dllimport) const char *obs_data_get_string(Handle, const char *);
__declspec(dllimport) Id obs_data_get_int(Handle, const char *);
__declspec(dllimport) void obs_data_set_string(Handle, const char *, const char *);
__declspec(dllimport) void obs_data_set_int(Handle, const char *, Id);
}

// obs_scale_type numeric order in OBS 33.
static constexpr const char *filters[] = {"disabled", "point", "bicubic", "bilinear", "lanczos", "area"};

struct Lookup {
    const char *source;
    Id id;
    int desired;
    Handle reply;
    Handle item = nullptr;
    bool ambiguous = false;
};

static bool match(Handle, Handle item, void *context)
{
    auto &q = *static_cast<Lookup *>(context);
    if ((q.id && q.id != obs_sceneitem_get_id(item)) ||
        strcmp(q.source, obs_source_get_name(obs_sceneitem_get_source(item))) != 0)
        return true;
    if (q.item) {
        q.ambiguous = true;
        return false;
    }
    q.item = item;
    return true;
}

// libobs passes the context first and the scene second, unlike in its item callbacks.
// Keep the scene locked from lookup through readback. Never retain a borrowed item.
static void update(void *context, Handle scene)
{
    auto &q = *static_cast<Lookup *>(context);
    obs_scene_enum_items(scene, match, context);
    if (!q.item || q.ambiguous) {
        obs_data_set_string(q.reply, "error", q.ambiguous ? "ambiguous" : "missing");
        return;
    }
    if (q.desired >= 0)
        obs_sceneitem_set_scale_filter(q.item, q.desired);
    int current = obs_sceneitem_get_scale_filter(q.item);
    if (current < 0 || current >= std::ssize(filters)) return;
    obs_data_set_string(q.reply, "source", q.source);
    obs_data_set_int(q.reply, "itemId", obs_sceneitem_get_id(q.item));
    obs_data_set_string(q.reply, "filter", filters[current]);
}

static void scale(Handle request, Handle reply, void *)
{
    const char *sceneName = obs_data_get_string(request, "scene");
    const char *source = obs_data_get_string(request, "source");
    const char *filter = obs_data_get_string(request, "filter");
    Id id = obs_data_get_int(request, "itemId");
    if (!*sceneName || !*source || id < 0) return;
    int desired = -1;
    if (*filter) {
        for (int i = 0; i < std::ssize(filters); ++i)
            if (!strcmp(filters[i], filter)) desired = i;
        if (desired < 0 || !id) return;
    }
    Handle owner = obs_get_source_by_name(sceneName);
    Handle scene = owner ? obs_scene_from_source(owner) : nullptr;
    if (scene && !strcmp(obs_source_get_name(owner), sceneName)) {
        Lookup lookup{source, id, desired, reply};
        obs_data_set_string(reply, "scene", sceneName);
        obs_scene_atomic_update(scene, update, &lookup);
    } else {
        obs_data_set_string(reply, "error", "missing");
    }
    if (owner) obs_source_release(owner);
}

struct Call {
    Data data{};
    Call() = default;
    Call(const Call &) = delete;
    Call &operator=(const Call &) = delete;
    ~Call() { bfree(data.stack); }
    template<class T> T get(const char *key)
    {
        T result{};
        calldata_get_data(&data, key, &result, sizeof(result));
        return result;
    }
};

static Handle websocket()
{
    Call call;
    if (!proc_handler_call(obs_get_proc_handler(), "obs_websocket_api_get_ph", &call.data)) return nullptr;
    return call.get<Handle>("ph");
}

static Handle vendor;
static bool registration(Handle ph, bool add)
{
    Call call;
    static struct { decltype(&scale) function; void *context; } callback{scale, nullptr};
    auto ptr = &callback;
    calldata_set_data(&call.data, "vendor", &vendor, sizeof(vendor));
    calldata_set_data(&call.data, "type", "ScaleFilter", sizeof("ScaleFilter"));
    if (add) calldata_set_data(&call.data, "callback", &ptr, sizeof(ptr));
    return proc_handler_call(ph, add ? "vendor_request_register" : "vendor_request_unregister", &call.data)
        && call.get<bool>("success");
}

#define MODULE extern "C" __declspec(dllexport)
MODULE uint32_t obs_module_ver() { return 33u << 24; }
MODULE void obs_module_set_pointer(Handle) {}
MODULE bool obs_module_load() { return true; }
MODULE void obs_module_post_load()
{
    Handle ph = websocket();
    if (!ph) return;
    Call call;
    calldata_set_data(&call.data, "name", "skyreach", sizeof("skyreach"));
    if (!proc_handler_call(ph, "vendor_register", &call.data)) return;
    vendor = call.get<Handle>("vendor");
    if (vendor && !registration(ph, true)) vendor = nullptr;
}
MODULE void obs_module_unload()
{
    if (vendor)
        if (Handle ph = websocket()) registration(ph, false);
    vendor = nullptr;
}
