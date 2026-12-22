// One-frame diagnostic for a separately configured D3D11 test host.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <bcrypt.h>
#include <d3d11.h>
#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <reshade.hpp>
#include <algorithm>
#include <array>
#include <atomic>
#include <bitset>
#include <charconv>
#include <chrono>
#include <condition_variable>
#include <cstring>
#include <deque>
#include <cwchar>
#include <filesystem>
#include <iomanip>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <sstream>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>
#include "tower_texture_inventory.hpp"
#include "fan_texture_inventory.hpp"
#include "draw_packet_inventory.hpp"
#include "fan_rt0_tiles.hpp"
#include "operation_trigger.hpp"

using namespace reshade;
using Microsoft::WRL::ComPtr;
#include "draw_identity.hpp"
#include "conditional_input.hpp"
#include "stencil_state.hpp"

namespace {
constexpr size_t slots = D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT;
constexpr size_t max_rows = 8192;
constexpr unsigned pixel_edge_limit = 512;
constexpr unsigned requested_pair_index = 0;
constexpr unsigned legacy_texture_count = 4;
constexpr unsigned core_slots = 2, early_slots = 3, late_slots = 5, neighbor_slots = 2;
constexpr unsigned early_begin = core_slots;
constexpr unsigned late_begin = early_begin + early_slots;
constexpr unsigned neighbor_begin = late_begin + late_slots;
constexpr unsigned terminal_index = neighbor_begin + neighbor_slots;
constexpr unsigned neighbor_distance = 5;
constexpr uint64_t fan_timeout_ms = 30000;
constexpr unsigned fan_coverage_slots = 2, fan_add_slots = 2;
constexpr unsigned fan_add_begin = terminal_index - fan_add_slots;
constexpr unsigned fan_lightning_slots = fan_add_begin - fan_coverage_slots;
constexpr unsigned fan_coverage_texture = 3, fan_lightning_texture = 4, fan_add_texture = 5;
constexpr size_t fan_observation_limit = 64;
constexpr unsigned fan_sequence_max_frames = 360;
unsigned requested_sequence_frames = 0;
// Set under gate only for a full-target sequence. Draw callbacks copy this
// geometry before releasing gate, so staging cannot inherit another request.
std::array<unsigned, 2> full_sequence_size{};
static_assert(fan_inventory::fingerprints[fan_coverage_texture].format == fan_inventory::storage::bc3);
static_assert(fan_inventory::fingerprints[fan_lightning_texture].format == fan_inventory::storage::bc1);
constexpr unsigned rgb_write_mask = D3D11_COLOR_WRITE_ENABLE_RED | D3D11_COLOR_WRITE_ENABLE_GREEN |
                                    D3D11_COLOR_WRITE_ENABLE_BLUE;
using tower_inventory::fingerprints;

struct matched_view { unsigned slot, texture; };
struct draw_arguments {
    bool indexed;
    uint32_t count, instances, first_element;
    int32_t base_vertex;
    uint32_t first_instance;
};
struct draw {
    draw_arguments args;
    bool reflected;
    unsigned bound_views;
    DWORD thread_id;
    D3D11_RENDER_TARGET_BLEND_DESC blend;
    std::vector<matched_view> matches;
    size_t draw_ordinal = 0;
    uint64_t key = 0;
    uint64_t multi_key = 0;
    uint64_t generic_key = 0;
};

// Draw keys accelerate lookup only. The full identity row remains authoritative.
// Use object-lifetime IDs (a D3D view's resource/description cannot change), never raw pointers.
uint64_t observed_draw_key(const draw &r, const draw_identity::row &id) {
    const auto &b = r.blend;
    const bool over = b.SrcBlend == D3D11_BLEND_SRC_ALPHA && b.DestBlend == D3D11_BLEND_INV_SRC_ALPHA &&
        (b.SrcBlendAlpha == D3D11_BLEND_ZERO || b.SrcBlendAlpha == D3D11_BLEND_ONE) &&
        b.DestBlendAlpha == D3D11_BLEND_INV_SRC_ALPHA;
    const bool add = b.SrcBlend == D3D11_BLEND_ONE && b.DestBlend == D3D11_BLEND_ONE &&
        b.SrcBlendAlpha == D3D11_BLEND_ZERO && b.DestBlendAlpha == D3D11_BLEND_ONE;
    if (id.incomplete_reason || id.predicated || !id.vs_id || !id.ps_id ||
        !r.args.count || !r.args.instances || r.bound_views > 16 || r.draw_ordinal > max_rows ||
        id.render_targets.empty() || id.render_targets.front().slot != 0 || !b.BlendEnable ||
        b.RenderTargetWriteMask != D3D11_COLOR_WRITE_ENABLE_ALL || (!over && !add) ||
        b.BlendOp != D3D11_BLEND_OP_ADD || b.BlendOpAlpha != D3D11_BLEND_OP_ADD) return 0;
    static constexpr uint64_t prime = 1099511628211ull;
    static const auto epoch = [] {
        uint64_t h = 14695981039346656037ull;
        for (char c : draw_identity::session_ids().session) h = (h ^ uint8_t(c)) * prime;
        return h;
    }();
    uint64_t h = epoch;
    const auto word = [&](uint32_t w) {
        for (unsigned i = 0; i < 4; ++i) { h = (h ^ uint8_t(w)) * prime; w >>= 8; }
    };
    const auto bindings = [&](const std::vector<draw_identity::binding> &items) {
        word(static_cast<uint32_t>(items.size()));
        for (const auto &v : items) { word(v.slot); word(v.view_id); word(v.resource_id); }
    };
    word(r.args.indexed); word(r.args.count); word(r.args.instances); word(r.reflected);
    if (add) word(0xadd00001u);
    word(b.SrcBlendAlpha); word(id.vs_id); word(id.ps_id);
    bindings(id.ps_srvs); bindings(id.render_targets);
    for (auto mask : id.color_write_masks) word(mask);
    const auto &d = id.depth;
    word(d.target.view_id); word(d.target.resource_id); word(d.bound); word(d.default_state);
    word(d.depth_test_enabled); word(d.stencil_test_enabled); word(d.depth_write_mask); word(d.stencil_write_mask);
    word(d.depth_may_write); word(d.stencil_may_write);
    return h == 0 ? 1 : h;
}

// Generic operation selection key (v2). Unlike observed_draw_key it ignores the
// element and instance counts, so a particle emitter whose vertex count changes
// every frame keeps one key, and it accepts any blend state; the replay itself
// rejects non-affine destination responses. Object-lifetime IDs only.
uint64_t generic_draw_key(const draw &r, const draw_identity::row &id) {
    const auto &b = r.blend;
    if (id.incomplete_reason || id.predicated || !id.vs_id || !id.ps_id || !r.args.count || !r.args.instances ||
        id.render_targets.empty() || id.render_targets.front().slot != 0) return 0;
    static constexpr uint64_t prime = 1099511628211ull;
    static const auto epoch = [] {
        uint64_t h = 1469598103934665603ull ^ 0x67656e6572696331ull;
        for (char c : draw_identity::session_ids().session) h = (h ^ uint8_t(c)) * prime;
        return h;
    }();
    uint64_t h = epoch;
    const auto word = [&](uint32_t w) {
        for (unsigned i = 0; i < 4; ++i) { h = (h ^ uint8_t(w)) * prime; w >>= 8; }
    };
    word(r.args.indexed); word(id.vs_id); word(id.ps_id);
    word(b.BlendEnable); word(b.SrcBlend); word(b.DestBlend); word(b.BlendOp);
    word(b.SrcBlendAlpha); word(b.DestBlendAlpha); word(b.BlendOpAlpha); word(b.RenderTargetWriteMask);
    // Only authored material textures identify the draw: block-compressed or
    // mipmapped 2D/3D textures. Games rotate single-level dynamic inputs
    // (per-frame 1x1 parameters, scene and depth copies) between Presents;
    // their resource IDs would give one draw a different key every frame.
    unsigned materials = 0;
    for (const auto &v : id.ps_srvs) {
        const bool texture = v.resource_dimension == D3D11_RESOURCE_DIMENSION_TEXTURE2D ||
                             v.resource_dimension == D3D11_RESOURCE_DIMENSION_TEXTURE3D;
        const auto f = v.resource_format;
        const bool compressed = (f >= DXGI_FORMAT_BC1_TYPELESS && f <= DXGI_FORMAT_BC5_SNORM) ||
                                (f >= DXGI_FORMAT_BC6H_TYPELESS && f <= DXGI_FORMAT_BC7_UNORM_SRGB);
        if (!texture || (!compressed && v.mip_levels <= 1)) continue;
        word(v.slot); word(v.resource_id);
        ++materials;
    }
    word(materials);
    // Targets by shape and format only: swap chains and post chains may
    // rotate the backing resources.
    word(static_cast<uint32_t>(id.render_targets.size()));
    for (const auto &v : id.render_targets) { word(v.slot); word(v.view_format); word(v.width); word(v.height); }
    const auto &d = id.depth;
    word(d.target.view_format); word(d.bound); word(d.depth_test_enabled); word(d.stencil_test_enabled);
    word(d.depth_write_mask); word(d.stencil_write_mask);
    return h == 0 ? 1 : h;
}

std::string draw_key_text(uint64_t key) {
    constexpr char digits[] = "0123456789abcdef";
    std::string out(16, '0');
    for (size_t i = out.size(); i != 0; --i) { out[i-1] = digits[key & 15]; key >>= 4; }
    return out;
}
#include "tower_ground_inventory.hpp"

struct surface_identity {
    ComPtr<ID3D11Texture2D> texture;
    ComPtr<ID3D11RenderTargetView> view;
};
struct draw_pipeline {
    std::bitset<D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT> render_targets;
    std::bitset<D3D11_1_UAV_SLOT_COUNT> output_uavs;
    std::bitset<D3D11_SO_BUFFER_SLOT_COUNT> stream_output;
    unsigned inspected_uav_slots = 0;
    bool predication = false;
    bool depth_stencil_bound = false, default_depth_stencil_state = false;
    bool depth_test = false, stencil_test = false;
    bool depth_may_write = false, stencil_may_write = false;
    DXGI_FORMAT depth_stencil_format = DXGI_FORMAT_UNKNOWN;
    UINT depth_stencil_view_flags = 0;
};
// Plain metadata and file bytes. A sequence file writer may own this base,
// while the derived staging objects stay on the game's immediate context.
struct pixel_report {
    size_t sequence = 0;
    const char *status = nullptr;
    const char *rule = nullptr;
    const char *layout = nullptr;
    DXGI_FORMAT resource_format = DXGI_FORMAT_UNKNOWN, view_format = DXGI_FORMAT_UNKNOWN;
    unsigned samples = 0, target_width = 0, target_height = 0;
    unsigned x = 0, y = 0, width = 0, height = 0, row_bytes = 0;
    bool srgb = false, forwarded = false, terminal = false;
    unsigned resource_id = 0, view_id = 0, back_buffer_index = 0;
    unsigned identity_resource_id = 0, identity_view_id = 0;
    uint64_t producer_cookie = 0, next_poll = 0;
    DWORD readback_thread = 0;
    std::optional<draw_pipeline> pipeline;
    std::string before_file, after_file;
    bool fan_expected_state = false;
    std::optional<unsigned> rgb_changed_pixels;
    bool packet_selected = false, alpha_witness = false, private_pair = false, multi_pair = false;
    bool conditional_pair = false;
    bool stencil_diagnostic = false;
    bool stencil_preflight_complete = false;
    size_t stencil_post_size = 0, stencil_planned_staging = 0, stencil_planned_packet = 0;
    unsigned stencil_input_copies = 0;
    std::optional<D3D11_DEPTH_STENCIL_DESC> stencil_state;
    unsigned stencil_state_id = 0, stencil_reference = 0;
    std::string stencil_post_bytes, stencil_post_file, stencil_post_sha;
    std::optional<conditional_input::inventory> conditional_inventory;
    uint64_t conditional_stage_us = 0, conditional_max_read_us = 0;
    unsigned conditional_read_polls = 0;
    size_t witness_file_bytes = 0;
    std::string packet_status, packet_bytes, packet_file, packet_inputs;
    std::vector<dp::packet_texture_input> private_textures;
    std::string packet_sha256, before_sha256, after_sha256;
};
struct pixel_capture : pixel_report {
    size_t burst_packet_limit = 0;
    size_t burst_bundle_limit = 0;
    bool burst_packet = false;
    unsigned conditional_vs = 0, conditional_ps = 0;
    bool burst_queue_limited = false;
    ComPtr<ID3D11Texture2D> before, after;
    bool stacked_pair = false;
    surface_identity identity;
    std::optional<dp::packet_readbacks> packet_staging;
    std::optional<dp::packet_readbacks> stencil_staging;
};
struct pixel_planes { std::string before, after; };
// Populated only on the producing immediate context and moved once into a CPU-only job.
std::array<pixel_planes, terminal_index + 1> multi_cpu_planes;
std::atomic<bool> multi_publication_active = false;

struct fan_observation {
    unsigned texture, slot;
    D3D11_RENDER_TARGET_BLEND_DESC blend;
    DXGI_FORMAT view_format;
    unsigned count = 1;
};

class native_draw_scope {
public:
    native_draw_scope(ID3D11DeviceContext *context, bool enabled) {
        if (enabled && SUCCEEDED(context->QueryInterface(IID_PPV_ARGS(&threading_))) &&
            threading_->GetMultithreadProtected()) {
            threading_->Enter();
            locked_ = true;
        }
    }
    ~native_draw_scope() {
        if (locked_) threading_->Leave();
    }
    native_draw_scope(const native_draw_scope &) = delete;
    native_draw_scope &operator=(const native_draw_scope &) = delete;
    bool known_threading() const { return threading_ != nullptr; }
    bool protected_context() const { return locked_; }
private:
    ComPtr<ID3D11Multithread> threading_;
    bool locked_ = false;
};

std::mutex gate;
std::atomic<bool> recording = false, done = false;
std::atomic<bool> report_pending = false;
std::atomic<bool> rearm_sidecar = false;
std::wstring report_path;
std::wstring request_path;
std::wstring profile_report_base;
std::string request_token;
HANDLE changes = INVALID_HANDLE_VALUE;
bool manual = false;
HMODULE profile_module = nullptr;
std::once_flag profile_once;
const char *configuration_source = "environment";
const char *pixel_capture_mode = "disabled";
bool pixel_capture_enabled = false;
bool observed_ffxiv_capture = false;
bool whole_tower = false;
bool fan_enabled = false, fan_active = false;
bool operation_mode = false;
bool tower_operation_mode = false;
// Generic affine operation sessions select draws by session-scoped generic
// keys that a preceding identity report published.
constexpr unsigned max_generic_keys = 128;
bool generic_operation_mode = false;
std::array<uint64_t, max_generic_keys> generic_selectors{};
unsigned generic_selector_count = 0;
std::string requested_generic_keys;
// 0.8.0-dev: a manual take may append ":ref" to request the same-frame reference.
bool requested_reference = false;
// ":ref-stage" also asks for the experimental rule C stage window (diagnostic).
bool requested_stage = false;
// ":ref-burst" / ":ref-stage-burst": every frame until the budget runs out
// (short diagnostic takes, e.g. a one-frame glow); otherwise sampled.
bool requested_continuous = false;
std::shared_ptr<draw_identity::frame_cache> generic_identity_cache;
// Per selected interval diagnostics: draw callbacks seen, identities that
// produced a key, incomplete identities, and selected matches. The first
// sampled interval also lists the keys of its blended draws.
struct generic_counters { unsigned calls = 0, keyed = 0, incomplete = 0, matched = 0; };
generic_counters generic_frame_counters;
bool generic_first_sampled = false;
std::vector<std::string> generic_first_blend_keys;
std::map<std::string, unsigned> generic_incomplete_reasons;
bool generic_selected(uint64_t key) {
    return key && std::find(generic_selectors.begin(), generic_selectors.begin() + generic_selector_count, key) !=
                  generic_selectors.begin() + generic_selector_count;
}
bool fan_packet_enabled = false, fan_packet_requested = false, sequence_witness_armed = false;
bool fan_light_packets_requested = false;
std::array<size_t, 2> fan_light_packet_sequences{}; // Screen, Add
unsigned fan_packet_attempt_present = 0;
size_t fan_packet_attempt_sequence = 0;
std::string fan_packet_attempt_detail;
const char *fan_status = nullptr;
uint64_t fan_deadline = 0, fan_started = 0, fan_elapsed = 0;
unsigned fan_waited_presents = 0, fan_rejected_draws = 0, fan_budget_dropped = 0;
unsigned fan_observations_dropped = 0, fan_identified_draws = 0, fan_unreflected_draws = 0;
const char *first_fan_stage_failure = nullptr;
std::array<unsigned, 3> fan_staged_draws{};
size_t fan_coverage_sequence = 0, fan_lightning_sequence = 0;
bool fan_anchors_share_target = false;
std::vector<fan_observation> fan_observations;
bool draw_packet_enabled = false;
bool generic_packets_enabled = false;
bool requested_pair_packet = false;
bool requested_conditional = false;
bool requested_stencil_diagnostic = false;
constexpr unsigned max_multi_keys = 3, max_multi_pairs = 4;
constexpr unsigned burst_length = 4;
constexpr size_t burst_frame_packet_limit = 8u * 1024 * 1024;
constexpr size_t burst_payload_limit = 80u * 1024 * 1024;
bool burst_collecting = false;
size_t burst_packet_left = 0;
size_t burst_queue_left = 0;
bool burst_queue_full = false, burst_terminal_reserved = false;
static_assert(max_multi_pairs <= terminal_index);
struct multi_request {
    std::array<uint64_t, max_multi_keys> keys{};
    unsigned count = 0;
    bool contains(uint64_t key) const {
        return key && std::find(keys.begin(), keys.begin() + count, key) != keys.begin() + count;
    }
};
multi_request requested_multi;
unsigned multi_matches = 0;
std::array<uint64_t, max_multi_pairs> multi_commands{};
std::atomic<bool> multi_watching = false;
std::atomic<uint64_t> multi_command_epoch = 0;
// 0.8.0-dev same-frame reference: a mutation on the immediate context ends a
// run of selected draws (defined with the operation sequence below).
void reference_event(api::command_list *list);
void reference_draw(api::command_list *list, bool selected);
inline void reference_mutation(api::command_list *list) { reference_event(list); }
template<class T> inline void reference_mutation(T) {}
template<class First, class... Args> bool observed_mutation(First first, Args...) {
    if (multi_watching.load(std::memory_order_relaxed)) multi_command_epoch.fetch_add(1, std::memory_order_relaxed);
    reference_mutation(first);
    return false;
}
constexpr uint64_t fan_reference_default_queue_bytes = 1536ull * 1024 * 1024;
// A lab profile may lower it (ReferenceQueueMiB) to exercise the yield path.
uint64_t reference_queue_bytes = fan_reference_default_queue_bytes;
// Codex 2026-12-12: the experimental stage window uses at most a quarter of
// the reference budget, charged as used (StageQueueMiB in a lab profile).
uint64_t stage_queue_bytes = fan_reference_default_queue_bytes / 4;
// Sampled references keep every frame of the opening (0.5 s at 60 Hz), then
// thin out evenly (ReferenceHeadFrames in a lab profile).
unsigned reference_head_frames = 30;
// Fault injection for the offline fixture only (lab profile keys; never set by
// the plugin). Every take that used one says so in its index ("testFaults").
struct reference_test_faults {
    // TestReferenceBusy=mask,first,count,attempts: the readback of the windows in
    // mask (1 interval, 2 stage) of frames [first, first+count) reports busy for
    // `attempts` tries (0: forever).
    unsigned busy_mask = 0, busy_first = 0, busy_count = 0, busy_attempts = 0;
    // Optional fifth number: 1 the count readback, 2 the pixel readback, 3 both (default).
    unsigned busy_phase = 3;
    // TestStaleMemory=1: the periodic memory poll reports a stale 32 MiB.
    bool stale_memory = false;
    // TestDiskHeadroomMiB=n: the writer sees the disk as reserve + n MiB minus
    // the bytes this take has written.
    uint64_t disk_headroom = 0;
    // TestMemoryCeilingMiB=n: the take sees at most n MiB of memory, less what it holds.
    uint64_t memory_ceiling = 0;
    // TestPause=point,ms: sleep at one point of the locking protocol, so another
    // thread reaches its own lock meanwhile (S6f, see reference_pause).
    unsigned pause_point = 0, pause_ms = 0;
    // TestReferenceWriteFail=frame,kind: publishing that frame's interval reference
    // fails. 1 its file, 2 the whole pass from there on, 3 its index fields (S6f),
    // 4 its index fields with the stream failing halfway (S8), 5 its index fields and
    // then removing its files as well (S9b).
    unsigned write_fail_frame = 0, write_fail_kind = 0;
    bool any() const {
        return busy_mask || stale_memory || disk_headroom || memory_ceiling || pause_point || write_fail_kind;
    }
    // The keys work only in a process started with GREEN_SCREEN_TEST_FAULTS=1
    // (the offline fixture sets it; the game never does). Otherwise they are
    // ignored and the ready marker says so (S6d).
    bool allowed = false, ignored = false;
} reference_test;
// 1: Present released the gate and does not hold the context yet. 2: a reference
// callback passed its first check and holds nothing. 3: a reference callback
// holds its locks. 4: a selected draw's reference copy holds its locks.
inline void reference_pause(unsigned point) {
    if (reference_test.pause_point == point) Sleep(reference_test.pause_ms);
}
// Lab only (ReferenceDiskReserveGiB): extra free space a reference write must
// leave, to exercise the disk-yield path without filling a real disk.
uint64_t reference_disk_extra_reserve = 0;
// Cheap check from every mutation callback, and the draw callback's note that
// its own draw was a selected one (set by reference_selected).
std::atomic<bool> reference_armed{false};
thread_local bool reference_selected_in_callback = false;
struct reference_draw_guard {
    api::command_list *list = nullptr;
    void arm(api::command_list *immediate_list) {
        list = immediate_list;
        reference_selected_in_callback = false;
    }
    ~reference_draw_guard() {
        if (list) reference_draw(list, reference_selected_in_callback);
        reference_selected_in_callback = false;
    }
};
template<class... Args> void observed_mutation_void(Args... args) { observed_mutation(args...); }
unsigned session_shot = 1, sampled_present = 0;
DWORD arm_present_thread = 0, sampled_present_thread = 0;
std::array<pixel_capture, terminal_index + 1> pixel_captures;
api::resource_desc sampled_back_buffer{};
uint64_t readback_deadline = 0;
bool readback_in_progress = false, readback_cancelled = false;
unsigned early_budget_dropped = 0, late_budget_dropped = 0, neighbor_budget_dropped = 0;
unsigned late_budget_borrowed = 0;
unsigned target_present = 3, presents = 0, draw_count = 0, indexed_count = 0, deferred = 0;
api::swapchain *chain = nullptr;
api::command_list *immediate = nullptr;
std::unordered_map<uint64_t, unsigned> textures;
std::unordered_map<uint64_t, unsigned> fan_textures;
std::unordered_map<uint64_t, std::bitset<slots>> shader_slots;
std::vector<draw> rows;
std::shared_ptr<draw_identity::frame_cache> identity_cache;
std::vector<draw_identity::row> identity_rows;
unsigned requested_pair_ordinal = 0;
uint64_t requested_draw_key = 0;
unsigned matched_key_ordinal = 0;
bool key_order_uncertain = false;
bool is_pair_request() { return requested_pair_ordinal || requested_draw_key || requested_multi.count; }
unsigned identity_indirect_draws = 0;
unsigned identity_deferred_submissions = 0;
std::unordered_map<api::command_list *, std::vector<uint64_t>> graphics_queries;

struct idle_present_qpc_window {
    std::array<int64_t, 121> ticks{};
    unsigned next = 0, count = 0, last_present = 0;

    void observe(unsigned present, int64_t qpc) {
        const auto previous = (next + ticks.size() - 1) % ticks.size();
        if (present != last_present + 1 || qpc <= ticks[previous]) count = 0;
        if (qpc <= 0) return;
        ticks[next] = qpc;
        last_present = present;
        next = (next + 1) % static_cast<unsigned>(ticks.size());
        count = std::min(count + 1, static_cast<unsigned>(ticks.size()));
    }
};
idle_present_qpc_window idle_present_qpc;

bool active_graphics_queries(api::command_list *list) {
    const auto found = graphics_queries.find(list);
    return found != graphics_queries.end() && !found->second.empty();
}

bool graphics_measurement(api::query_type type) {
    return type != api::query_type::timestamp;
}

bool begin_graphics_query(api::command_list *list, api::query_heap heap, api::query_type type, uint32_t) {
    if (graphics_measurement(type)) {
        std::lock_guard lock(gate);
        graphics_queries[list].push_back(heap.handle);
    }
    return false;
}

bool end_graphics_query(api::command_list *list, api::query_heap heap, api::query_type type, uint32_t) {
    if (graphics_measurement(type)) {
        std::lock_guard lock(gate);
        const auto found = graphics_queries.find(list);
        if (found != graphics_queries.end()) {
            auto &active = found->second;
            active.erase(std::remove(active.begin(), active.end(), heap.handle), active.end());
            if (active.empty()) graphics_queries.erase(found);
        }
    }
    return false;
}

void record_operation(std::unique_lock<std::mutex> &, api::command_list *, ID3D11DeviceContext *,
                      ID3D11RenderTargetView *, const native_draw_scope &, const draw_arguments &, const draw &,
                      DXGI_FORMAT, bool, bool, bool, bool, unsigned);
void record_generic_operation(std::unique_lock<std::mutex> &, api::command_list *, ID3D11DeviceContext *,
                              ID3D11RenderTargetView *, const native_draw_scope &, const draw_arguments &, unsigned);
void record_tower_operation(std::unique_lock<std::mutex> &, api::command_list *, ID3D11DeviceContext *,
                            ID3D11RenderTargetView *, const native_draw_scope &, const draw &, DXGI_FORMAT, unsigned);

uint64_t thread_cookie() {
    static std::atomic<uint64_t> next{1};
    thread_local const uint64_t cookie = next.fetch_add(1, std::memory_order_relaxed);
    return cookie;
}

void finish_report(api::command_list *list, bool in_present_callback);
bool waiting_for_operation_trigger();

std::filesystem::path module_path(HMODULE module = nullptr) {
    wchar_t path[32768]{};
    DWORD n = GetModuleFileNameW(module, path, static_cast<DWORD>(std::size(path)));
    return (!n || n >= std::size(path)) ? std::filesystem::path{} : std::filesystem::path(path);
}

bool fixture_host(const std::wstring &name) {
    return _wcsicmp(name.c_str(), L"tower_draw_lab.exe") == 0 || _wcsicmp(name.c_str(), L"tower_draw_pair.exe") == 0;
}

bool test_client_host(const std::wstring &name) {
    return _wcsicmp(name.c_str(), L"ffxiv_dx11.exe") == 0;
}

void configure_pixel_capture() {
    wchar_t value[2]{};
    if (GetEnvironmentVariableW(L"GREEN_SCREEN_DRAW_PIXELS", value, static_cast<DWORD>(std::size(value))) != 1 ||
        value[0] != L'1') return;
    const auto host = module_path().filename().wstring();
    observed_ffxiv_capture = manual && test_client_host(host);
    pixel_capture_enabled = fixture_host(host) || observed_ffxiv_capture;
    pixel_capture_mode = pixel_capture_enabled ? "before_after_rt0" : "unsupported_host_or_frame_mode";
    whole_tower = pixel_capture_enabled &&
        GetEnvironmentVariableW(L"GREEN_SCREEN_DRAW_WHOLE_TOWER", value, static_cast<DWORD>(std::size(value))) == 1 &&
        value[0] == L'1';
    fan_enabled = pixel_capture_enabled && manual &&
        GetEnvironmentVariableW(L"GREEN_SCREEN_DRAW_FAN_CAST", value, static_cast<DWORD>(std::size(value))) == 1 &&
        value[0] == L'1';
    const bool capture_packet =
        GetEnvironmentVariableW(L"GREEN_SCREEN_DRAW_PACKET", value, static_cast<DWORD>(std::size(value))) == 1 &&
        value[0] == L'1';
    draw_packet_enabled = whole_tower && capture_packet;
    fan_packet_enabled = fan_enabled && capture_packet;
}

bool configure_environment(bool &allow_profile) {
    wchar_t path[32768]{};
    SetLastError(ERROR_SUCCESS);
    DWORD length = GetEnvironmentVariableW(L"GREEN_SCREEN_DRAW_REPORT", path, static_cast<DWORD>(std::size(path)));
    allow_profile = length == 0 && GetLastError() == ERROR_ENVVAR_NOT_FOUND;
    if (!length || length >= std::size(path) || !std::filesystem::path(path).is_absolute()) return false;
    report_path = path;
    char number[12]{};
    DWORD n = GetEnvironmentVariableA("GREEN_SCREEN_DRAW_FRAME", number, static_cast<DWORD>(std::size(number)));
    if (n >= std::size(number)) return false;
    if (std::strcmp(number, "manual") == 0) {
        const auto root = std::filesystem::path(path).root_name().wstring();
        if (root.size() != 2 || root[1] != L':') return false;
        manual = true;
        request_path = report_path + L".arm";
    } else if (n) {
        const auto parsed = std::from_chars(number, number + n, target_present);
        if (parsed.ec != std::errc{} || parsed.ptr != number + n || target_present < 2) return false;
    }
    configure_pixel_capture();
    return true;
}

bool local_fixed_path(const std::filesystem::path &path) {
    const auto drive = path.root_name().wstring();
    return path.is_absolute() && drive.size() == 2 && drive[1] == L':' &&
           GetDriveTypeW(path.root_path().c_str()) == DRIVE_FIXED;
}

std::filesystem::path fixed_report_directory(const std::filesystem::path &directory) {
    if (!local_fixed_path(directory)) return {};
    HANDLE file = CreateFileW(directory.c_str(), FILE_READ_ATTRIBUTES,
                              FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                              FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (file == INVALID_HANDLE_VALUE) return {};
    BY_HANDLE_FILE_INFORMATION info{};
    wchar_t resolved[32768]{};
    const bool is_directory = GetFileInformationByHandle(file, &info) && (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY);
    const DWORD size = is_directory ? GetFinalPathNameByHandleW(file, resolved, static_cast<DWORD>(std::size(resolved)),
                                                                FILE_NAME_NORMALIZED | VOLUME_NAME_DOS) : 0;
    CloseHandle(file);
    if (!size || size >= std::size(resolved) || std::wcsncmp(resolved, L"\\\\?\\", 4) != 0) return {};
    // Resolve the directory first so a link under a fixed drive cannot select a network share.
    const std::filesystem::path final_path(resolved + 4);
    return local_fixed_path(final_path) ? final_path : std::filesystem::path{};
}

std::wstring decode_profile(const std::filesystem::path &path) {
    constexpr size_t max_profile_bytes = 128 * 1024;
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                              FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (file == INVALID_HANDLE_VALUE) return {};
    BY_HANDLE_FILE_INFORMATION info{};
    if (GetFileType(file) != FILE_TYPE_DISK || !GetFileInformationByHandle(file, &info) || info.nFileSizeHigh != 0 ||
        info.nFileSizeLow == 0 || info.nFileSizeLow > max_profile_bytes ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) {
        CloseHandle(file);
        return {};
    }
    std::string bytes(info.nFileSizeLow, '\0');
    DWORD read = 0;
    const bool read_all = ReadFile(file, bytes.data(), info.nFileSizeLow, &read, nullptr) && read == info.nFileSizeLow;
    CloseHandle(file);
    if (!read_all || bytes.find('\0') != std::string::npos) return {};
    std::string_view input(bytes);
    if (input.substr(0, 3) == "\xef\xbb\xbf") input.remove_prefix(3);
    const auto length = static_cast<int>(input.size());
    const int needed = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, input.data(), length, nullptr, 0);
    if (!needed) return {};
    std::wstring text(needed, L'\0');
    if (!MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, input.data(), length, text.data(), needed)) return {};
    return text;
}

std::wstring_view trim_profile(std::wstring_view text) {
    const size_t start = text.find_first_not_of(L" \t\r");
    if (start == std::wstring_view::npos) return {};
    const size_t end = text.find_last_not_of(L" \t\r");
    return text.substr(start, end - start + 1);
}

std::filesystem::path profile_directory(const std::filesystem::path &profile, bool &capture_whole_tower,
                                        bool &capture_packet, bool &capture_shader_cache, bool &capture_fan,
                                        uint64_t &reference_queue, uint64_t &reference_disk_extra,
                                        uint64_t &stage_queue, unsigned &reference_head) {
    std::wistringstream input(decode_profile(profile));
    std::wstring line, directory;
    {
        wchar_t flag[4]{};
        reference_test = {};
        reference_test.allowed = GetEnvironmentVariableW(L"GREEN_SCREEN_TEST_FAULTS", flag, 4) == 1 && flag[0] == L'1';
    }
    bool in_capture = false;
    bool has_whole_tower_setting = false, has_packet_setting = false;
    bool has_shader_cache_setting = false, has_fan_setting = false;
    for (; std::getline(input, line); ) {
        const auto text = trim_profile(line);
        if (text.empty() || text.front() == L';' || text.front() == L'#') continue;
        if (text.front() == L'[') {
            if (text.back() != L']') return {};
            const std::wstring section(trim_profile(text.substr(1, text.size() - 2)));
            in_capture = _wcsicmp(section.c_str(), L"capture") == 0;
            continue;
        }
        if (!in_capture) continue;
        const size_t equals = text.find(L'=');
        if (equals == std::wstring_view::npos) return {};
        const std::wstring key(trim_profile(text.substr(0, equals)));
        if (_wcsicmp(key.c_str(), L"FanCast") == 0) {
            const auto value = trim_profile(text.substr(equals + 1));
            if (has_fan_setting || (value != L"0" && value != L"1")) return {};
            has_fan_setting = true;
            capture_fan = value == L"1";
            continue;
        }
        if (_wcsicmp(key.c_str(), L"ReferenceDiskReserveGiB") == 0) {
            const auto value = trim_profile(text.substr(equals + 1));
            uint64_t gib = 0;
            for (const auto c : value) {
                if (c < L'0' || c > L'9' || gib > 1000000) return {};
                gib = gib * 10 + unsigned(c - L'0');
            }
            if (!gib || gib > 1000000) return {};
            reference_disk_extra = gib << 30;
            continue;
        }
        if (_wcsicmp(key.c_str(), L"ReferenceQueueMiB") == 0) {
            const auto value = trim_profile(text.substr(equals + 1));
            unsigned mib = 0;
            for (const auto c : value) {
                if (c < L'0' || c > L'9' || mib > 4096) return {};
                mib = mib * 10 + unsigned(c - L'0');
            }
            if (!mib || mib > 4096) return {};
            reference_queue = uint64_t(mib) * 1024 * 1024;
            continue;
        }
        if (_wcsicmp(key.c_str(), L"StageQueueMiB") == 0 || _wcsicmp(key.c_str(), L"ReferenceHeadFrames") == 0) {
            const auto value = trim_profile(text.substr(equals + 1));
            unsigned number = 0;
            for (const auto c : value) {
                if (c < L'0' || c > L'9' || number > 4096) return {};
                number = number * 10 + unsigned(c - L'0');
            }
            if (number > 4096) return {};
            if (_wcsicmp(key.c_str(), L"StageQueueMiB") == 0) {
                if (!number) return {};
                stage_queue = uint64_t(number) * 1024 * 1024;
            } else {
                reference_head = number;
            }
            continue;
        }
        if (_wcsicmp(key.c_str(), L"TestReferenceBusy") == 0 || _wcsicmp(key.c_str(), L"TestStaleMemory") == 0 ||
            _wcsicmp(key.c_str(), L"TestDiskHeadroomMiB") == 0 || _wcsicmp(key.c_str(), L"TestMemoryCeilingMiB") == 0 ||
            _wcsicmp(key.c_str(), L"TestPause") == 0 || _wcsicmp(key.c_str(), L"TestReferenceWriteFail") == 0) {
            // Checked before the value is parsed (S6e): without the flag a test key,
            // even a malformed one, is ignored and never breaks the profile.
            if (!reference_test.allowed) {
                reference_test.ignored = true;
                continue;
            }
            const auto value = trim_profile(text.substr(equals + 1));
            std::array<unsigned, 5> numbers{};
            size_t count = 0;
            unsigned number = 0;
            bool digits = false;
            for (const auto c : std::wstring(value) + L",") {
                if (c == L',') {
                    if (!digits || count == numbers.size()) return {};
                    numbers[count++] = number;
                    number = 0;
                    digits = false;
                } else if (c >= L'0' && c <= L'9' && number <= 100000000) {
                    number = number * 10 + unsigned(c - L'0');
                    digits = true;
                } else {
                    return {};
                }
            }
            if (_wcsicmp(key.c_str(), L"TestReferenceBusy") == 0) {
                if ((count != 4 && count != 5) || !numbers[0] || numbers[0] > 3) return {};
                reference_test.busy_mask = numbers[0];
                reference_test.busy_first = numbers[1];
                reference_test.busy_count = numbers[2];
                reference_test.busy_attempts = numbers[3];
                if (count == 5) {
                    if (!numbers[4] || numbers[4] > 3) return {};
                    reference_test.busy_phase = numbers[4];
                }
            } else if (_wcsicmp(key.c_str(), L"TestReferenceWriteFail") == 0) {
                if (count != 2 || !numbers[1] || numbers[1] > 5) return {};
                reference_test.write_fail_frame = numbers[0];
                reference_test.write_fail_kind = numbers[1];
            } else if (_wcsicmp(key.c_str(), L"TestPause") == 0) {
                if (count != 2 || !numbers[0] || numbers[0] > 4 || !numbers[1] || numbers[1] > 1000) return {};
                reference_test.pause_point = numbers[0];
                reference_test.pause_ms = numbers[1];
            } else if (_wcsicmp(key.c_str(), L"TestMemoryCeilingMiB") == 0) {
                if (count != 1 || !numbers[0]) return {};
                reference_test.memory_ceiling = uint64_t(numbers[0]) << 20;
            } else if (_wcsicmp(key.c_str(), L"TestStaleMemory") == 0) {
                if (count != 1 || numbers[0] > 1) return {};
                reference_test.stale_memory = numbers[0] == 1;
            } else {
                if (count != 1 || !numbers[0]) return {};
                reference_test.disk_headroom = uint64_t(numbers[0]) << 20;
            }
            continue;
        }
        if (_wcsicmp(key.c_str(), L"DrawPacket") == 0) {
            const auto value = trim_profile(text.substr(equals + 1));
            if (has_packet_setting || (value != L"0" && value != L"1")) return {};
            has_packet_setting = true;
            capture_packet = value == L"1";
            continue;
        }
        if (_wcsicmp(key.c_str(), L"ShaderCache") == 0) {
            const auto value = trim_profile(text.substr(equals + 1));
            if (has_shader_cache_setting || (value != L"0" && value != L"1")) return {};
            has_shader_cache_setting = true;
            capture_shader_cache = value == L"1";
            continue;
        }
        if (_wcsicmp(key.c_str(), L"WholeTower") == 0) {
            const auto value = trim_profile(text.substr(equals + 1));
            if (has_whole_tower_setting || (value != L"0" && value != L"1")) return {};
            has_whole_tower_setting = true;
            capture_whole_tower = value == L"1";
            continue;
        }
        if (_wcsicmp(key.c_str(), L"ReportDirectory") != 0) continue;
        if (!directory.empty()) return {};
        directory = trim_profile(text.substr(equals + 1));
        if (directory.empty()) return {};
    }
    return fixed_report_directory(directory);
}

void init_profile(api::device *device) {
    if (device->get_api() != api::device_api::d3d11) return;
    std::call_once(profile_once, [] {
        const auto parent = module_path(profile_module).parent_path();
        if (!local_fixed_path(parent)) return;
        const auto profile = parent / L"GreenScreenDrawProbe.lab.ini";
        if (GetFileAttributesW(profile.c_str()) == INVALID_FILE_ATTRIBUTES) return;
        bool capture_whole_tower = false, capture_packet = false, capture_shader_cache = false;
        bool capture_fan = false;
        const auto directory = profile_directory(profile, capture_whole_tower, capture_packet, capture_shader_cache,
                                                 capture_fan, reference_queue_bytes, reference_disk_extra_reserve,
                                                 stage_queue_bytes, reference_head_frames);
        if (directory.empty()) {
            log::message(log::level::warning, "Draw probe lab profile needs a valid UTF-8 file and an existing local fixed-drive report directory.");
            return;
        }
        FILETIME started{}, exited{}, kernel{}, user{};
        if (!GetProcessTimes(GetCurrentProcess(), &started, &exited, &kernel, &user)) GetSystemTimeAsFileTime(&started);
        const auto stamp = (uint64_t(started.dwHighDateTime) << 32) | started.dwLowDateTime;
        const auto filename = L"draws-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(stamp);
        profile_report_base = (directory / filename).wstring();
        report_path = profile_report_base + L".json";
        request_path = report_path + L".arm";
        manual = true;
        configuration_source = "sidecar";
        pixel_capture_enabled = true;
        observed_ffxiv_capture = test_client_host(module_path().filename().wstring());
        pixel_capture_mode = "before_after_rt0";
        whole_tower = capture_whole_tower;
        fan_enabled = capture_fan;
        draw_packet_enabled = whole_tower && capture_packet;
        fan_packet_enabled = fan_enabled && capture_packet;
        generic_packets_enabled = capture_packet;
        if (generic_packets_enabled && capture_shader_cache)
            dp::open_shader_cache(profile_report_base + L".shader-cache.tmp");
        rearm_sidecar.store(whole_tower || fan_enabled);
        done.store(false);
    });
}

void init_texture(api::device *device, const api::resource_desc &desc, const api::subresource_data *data,
                  api::resource_usage, api::resource resource) {
    if ((done.load() && !rearm_sidecar.load()) || !data || !data->data || device->get_api() != api::device_api::d3d11 ||
        desc.type != api::resource_type::texture_2d) return;
    const auto &tex = desc.texture;
    if (tex.depth_or_layers != 1 || tex.samples != 1) return;
    const bool bc1 = tex.format == api::format::bc1_unorm || tex.format == api::format::bc1_unorm_srgb ||
                     tex.format == api::format::bc1_typeless;
    const bool bc3 = tex.format == api::format::bc3_unorm || tex.format == api::format::bc3_unorm_srgb ||
                     tex.format == api::format::bc3_typeless;
    const bool a8 = tex.format == api::format::a8_unorm;
    if (!bc1 && !((whole_tower || fan_enabled) && a8) && !(fan_enabled && bc3)) return;
    const unsigned texture_count = whole_tower ? static_cast<unsigned>(std::size(fingerprints)) : legacy_texture_count;
    const auto tower_description = [&](const tower_inventory::texture &fp) {
        const bool format_matches = (bc1 && fp.format == tower_inventory::storage::bc1) ||
                                    (a8 && whole_tower && fp.format == tower_inventory::storage::a8);
        return format_matches && fp.width == tex.width && fp.height == tex.height;
    };
    const auto fan_description = [&](const fan_inventory::texture &fp) {
        const bool format_matches = (bc1 && fp.format == fan_inventory::storage::bc1) ||
                                    (bc3 && fp.format == fan_inventory::storage::bc3) ||
                                    (a8 && fp.format == fan_inventory::storage::a8);
        return format_matches && fp.width == tex.width && fp.height == tex.height;
    };
    const bool tower_candidate = std::any_of(fingerprints, fingerprints + texture_count, tower_description);
    const bool fan_candidate = fan_enabled &&
        std::any_of(std::begin(fan_inventory::fingerprints), std::end(fan_inventory::fingerprints), fan_description);
    if (!tower_candidate && !fan_candidate) return;

    // A creation-time digest remains a valid identity for immutable resources only.
    auto native = reinterpret_cast<ID3D11Resource *>(resource.handle);
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(native->QueryInterface(IID_PPV_ARGS(&texture)))) return;
    D3D11_TEXTURE2D_DESC actual{};
    texture->GetDesc(&actual);
    if (actual.Usage != D3D11_USAGE_IMMUTABLE) return;
    const unsigned stride = a8 ? tex.width : ((tex.width + 3) / 4) * (bc1 ? 8 : 16);
    const unsigned height = a8 ? tex.height : (tex.height + 3) / 4;
    if (data->row_pitch < stride) return;
    std::vector<UCHAR> blocks(stride * height);
    const auto *base = static_cast<const UCHAR *>(data->data);
    for (unsigned y = 0; y < height; ++y)
        std::memcpy(blocks.data() + y * stride, base + size_t(y) * data->row_pitch, stride);
    UCHAR digest[32]{};
    if (BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0, blocks.data(),
                   static_cast<ULONG>(blocks.size()), digest, sizeof(digest)) < 0) return;
    constexpr char hex[] = "0123456789abcdef";
    char text[65]{};
    for (unsigned i = 0; i < sizeof(digest); ++i) {
        text[i * 2] = hex[digest[i] >> 4];
        text[i * 2 + 1] = hex[digest[i] & 15];
    }
    const auto find_index = [&](const auto *begin, const auto *end, const auto &description) {
        const auto match = std::find_if(begin, end, [&](const auto &fp) {
            return description(fp) && fp.mip0_bytes == blocks.size() && std::strcmp(text, fp.hash) == 0;
        });
        return match == end ? -1 : static_cast<int>(match - begin);
    };
    const auto tower_index = tower_candidate ? find_index(fingerprints, fingerprints + texture_count, tower_description) : -1;
    const auto fan_index = fan_candidate ? find_index(std::begin(fan_inventory::fingerprints),
                                                      std::end(fan_inventory::fingerprints), fan_description) : -1;
    if (tower_index >= 0 || fan_index >= 0) {
        std::lock_guard lock(gate);
        if (tower_index >= 0) textures[resource.handle] = static_cast<unsigned>(tower_index);
        if (fan_index >= 0) fan_textures[resource.handle] = static_cast<unsigned>(fan_index);
    }
}

void init_pipeline(api::device *device, api::pipeline_layout, uint32_t count,
                   const api::pipeline_subobject *parts, api::pipeline pipeline) {
    if ((done.load() && !rearm_sidecar.load()) || device->get_api() != api::device_api::d3d11) return;
    if (draw_packet_enabled || fan_packet_enabled || generic_packets_enabled) dp::remember(device, parts, count, pipeline);
    for (uint32_t i = 0; i < count; ++i) {
        if (parts[i].type != api::pipeline_subobject_type::pixel_shader || parts[i].count != 1) continue;
        const auto &shader = *static_cast<const api::shader_desc *>(parts[i].data);
        ComPtr<ID3D11ShaderReflection> reflection;
        if (FAILED(D3DReflect(shader.code, shader.code_size, IID_PPV_ARGS(&reflection)))) return;
        D3D11_SHADER_DESC desc{};
        if (FAILED(reflection->GetDesc(&desc))) return;
        std::bitset<slots> used;
        for (unsigned j = 0; j < desc.BoundResources; ++j) {
            D3D11_SHADER_INPUT_BIND_DESC binding{};
            if (FAILED(reflection->GetResourceBindingDesc(j, &binding))) return;
            if (binding.Type != D3D_SIT_TEXTURE || binding.BindPoint >= slots) continue;
            const unsigned limit = std::min<unsigned>(binding.BindCount, unsigned(slots) - binding.BindPoint);
            for (unsigned k = 0; k < limit; ++k) used.set(binding.BindPoint + k);
        }
        std::lock_guard lock(gate);
        shader_slots[pipeline.handle] = used;
    }
}

void destroy_texture(api::device *, api::resource r) {
    if (!done.load() || rearm_sidecar.load()) {
        std::lock_guard lock(gate);
        textures.erase(r.handle);
        if (fan_enabled) fan_textures.erase(r.handle);
    }
}
void destroy_pipeline(api::device *device, api::pipeline p) {
    if (draw_packet_enabled || fan_packet_enabled || generic_packets_enabled) dp::forget(device, p);
    if (!done.load() || rearm_sidecar.load()) { std::lock_guard lock(gate); shader_slots.erase(p.handle); }
}
void destroy_device(api::device *device) {
    if (draw_packet_enabled || fan_packet_enabled || generic_packets_enabled) dp::forget(device);
}

D3D11_RENDER_TARGET_BLEND_DESC read_blend(ID3D11DeviceContext *context, draw_identity::row *identity = nullptr) {
    ComPtr<ID3D11BlendState> state;
    context->OMGetBlendState(&state, nullptr, nullptr);
    if (state) {
        D3D11_BLEND_DESC desc{};
        state->GetDesc(&desc);
        if (identity) {
            auto &masks = identity->color_write_masks;
            for (size_t slot = 0; slot < masks.size(); ++slot)
                masks[slot] = desc.RenderTarget[desc.IndependentBlendEnable ? slot : 0].RenderTargetWriteMask;
        }
        return desc.RenderTarget[0];
    }
    if (identity) identity->color_write_masks.fill(D3D11_COLOR_WRITE_ENABLE_ALL);
    return {FALSE, D3D11_BLEND_ONE, D3D11_BLEND_ZERO, D3D11_BLEND_OP_ADD,
            D3D11_BLEND_ONE, D3D11_BLEND_ZERO, D3D11_BLEND_OP_ADD, D3D11_COLOR_WRITE_ENABLE_ALL};
}

bool rgb_blend_consistent(const D3D11_RENDER_TARGET_BLEND_DESC &blend, bool screen) {
    if (!blend.BlendEnable || blend.BlendOp != D3D11_BLEND_OP_ADD) return false;
    if (screen) {
        return (blend.SrcBlend == D3D11_BLEND_ONE && blend.DestBlend == D3D11_BLEND_INV_SRC_COLOR) ||
               (blend.SrcBlend == D3D11_BLEND_INV_DEST_COLOR && blend.DestBlend == D3D11_BLEND_ONE);
    }
    return blend.DestBlend == D3D11_BLEND_ONE &&
           (blend.SrcBlend == D3D11_BLEND_ONE || blend.SrcBlend == D3D11_BLEND_SRC_ALPHA);
}

struct capture_match { int index = -1; const char *rule = nullptr; };

unsigned texture_mask(const draw &row) {
    unsigned used = 0;
    for (const auto &match : row.matches) used |= 1u << match.texture;
    return used;
}

bool request_screen_packet() {
    return session_shot % 2 == 0;
}

const char *packet_layer() {
    return request_screen_packet() ? "definition_2_outer_screen" : "definition_0_indexed_alpha_add";
}

bool has_packet_textures(const draw &row) {
    return row.reflected && texture_mask(row) == (request_screen_packet() ? 0x007u : 0x0c0u);
}

bool matches_packet_layer(const draw &row) {
    if (!has_packet_textures(row) || (row.blend.RenderTargetWriteMask & rgb_write_mask) != rgb_write_mask) return false;
    if (request_screen_packet()) return rgb_blend_consistent(row.blend, true);
    return row.args.indexed && rgb_blend_consistent(row.blend, false) && row.blend.SrcBlend == D3D11_BLEND_SRC_ALPHA;
}

bool alpha_over(const D3D11_RENDER_TARGET_BLEND_DESC &blend) {
    return blend.BlendEnable && blend.BlendOp == D3D11_BLEND_OP_ADD &&
           (blend.SrcBlend == D3D11_BLEND_SRC_ALPHA || blend.SrcBlend == D3D11_BLEND_ONE) &&
           blend.DestBlend == D3D11_BLEND_INV_SRC_ALPHA;
}

capture_match capture_profile(const draw &row, unsigned texture_set) {
    if ((row.blend.RenderTargetWriteMask & rgb_write_mask) != rgb_write_mask) return {};
    const auto used = texture_set & ((1u << legacy_texture_count) - 1);
    const bool tower_body = used == 0x007;
    if (tower_body && rgb_blend_consistent(row.blend, true)) return {0, "authored_screen"};
    if (used == 0x00a && rgb_blend_consistent(row.blend, false)) return {1, "authored_add"};
    if (observed_ffxiv_capture && tower_body && row.matches.size() == 3 && row.args.indexed &&
        row.matches[0].slot == 0 && row.matches[0].texture == 0 && row.matches[1].slot == 1 &&
        row.matches[1].texture == 1 && row.matches[2].slot == 2 && row.matches[2].texture == 2 &&
        alpha_over(row.blend) && row.blend.SrcBlend == D3D11_BLEND_SRC_ALPHA)
        return {0, "observed_ffxiv_src_alpha_over"};
    return {};
}

bool exact_texture_set(unsigned used) {
    if ((used & (used - 1)) == 0) return false; // A single texture can be shared across definitions.
    return std::any_of(std::begin(tower_inventory::particles), std::end(tower_inventory::particles),
                       [&](const auto &particle) { return particle.texture_mask == used; });
}

capture_match first_open_capture(unsigned first, unsigned count, const char *rule, unsigned &dropped) {
    for (unsigned i = first; i < first + count; ++i) {
        if (!pixel_captures[i].sequence) return {static_cast<int>(i), rule};
    }
    ++dropped;
    return {};
}

capture_match select_capture(const draw &row, size_t sequence) {
    if (!pixel_capture_enabled) return {};
    const unsigned used = texture_mask(row);
    const auto core = capture_profile(row, used);
    if (core.index >= 0 && !pixel_captures[core.index].sequence) return core;
    if (!whole_tower || !(row.blend.RenderTargetWriteMask & rgb_write_mask) ||
        !row.blend.BlendEnable || row.blend.BlendOp != D3D11_BLEND_OP_ADD) return {};

    const auto last_anchor = std::max(pixel_captures[0].sequence, pixel_captures[1].sequence);
    if (used) {
        const auto *rule = exact_texture_set(used) ? "inventory_texture_set" : "inventory_partial_or_shared";
        if (!last_anchor) return first_open_capture(early_begin, early_slots, rule, early_budget_dropped);
        // After the first anchor, no future inventory draw can be classified as early.
        for (unsigned i = late_begin; i < neighbor_begin; ++i) {
            if (!pixel_captures[i].sequence) return {static_cast<int>(i), rule};
        }
        const auto spare = first_open_capture(early_begin, early_slots, rule, late_budget_dropped);
        if (spare.index >= 0) ++late_budget_borrowed;
        return spare;
    }
    if (pixel_captures[0].sequence && pixel_captures[1].sequence && sequence - last_anchor <= neighbor_distance &&
        row.reflected && row.bound_views && (rgb_blend_consistent(row.blend, false) ||
        rgb_blend_consistent(row.blend, true) || alpha_over(row.blend))) {
        return first_open_capture(neighbor_begin, neighbor_slots, "neighbor_after_anchors", neighbor_budget_dropped);
    }
    return {};
}

bool has_predication(ID3D11DeviceContext *context) {
    ComPtr<ID3D11Predicate> predicate;
    BOOL predicate_value = FALSE;
    context->GetPredication(&predicate, &predicate_value);
    return bool(predicate);
}

template<typename Interface, size_t Size>
std::bitset<Size> bound_slots(Interface *(&bindings)[Size]) {
    std::bitset<Size> active;
    for (size_t slot = 0; slot < Size; ++slot) {
        if (!bindings[slot]) continue;
        active.set(slot);
        bindings[slot]->Release();
    }
    return active;
}

void inspect_depth_stencil(ID3D11DeviceContext *context, ID3D11DepthStencilView *view, draw_pipeline &pipeline) {
    ComPtr<ID3D11DepthStencilState> state;
    context->OMGetDepthStencilState(&state, nullptr);
    pipeline.default_depth_stencil_state = !state;
    D3D11_DEPTH_STENCIL_DESC desc = CD3D11_DEPTH_STENCIL_DESC(D3D11_DEFAULT);
    if (state) state->GetDesc(&desc);
    pipeline.depth_test = desc.DepthEnable != FALSE;
    pipeline.stencil_test = desc.StencilEnable != FALSE;
    pipeline.depth_stencil_bound = view != nullptr;
    if (!view) return;

    D3D11_DEPTH_STENCIL_VIEW_DESC view_desc{};
    view->GetDesc(&view_desc);
    pipeline.depth_stencil_format = view_desc.Format;
    pipeline.depth_stencil_view_flags = view_desc.Flags;
    pipeline.depth_may_write = !(view_desc.Flags & D3D11_DSV_READ_ONLY_DEPTH) &&
                               pipeline.depth_test && desc.DepthWriteMask == D3D11_DEPTH_WRITE_MASK_ALL;
    const bool has_stencil = view_desc.Format == DXGI_FORMAT_D24_UNORM_S8_UINT ||
                             view_desc.Format == DXGI_FORMAT_D32_FLOAT_S8X24_UINT;
    pipeline.stencil_may_write = has_stencil && !(view_desc.Flags & D3D11_DSV_READ_ONLY_STENCIL) &&
                                 pipeline.stencil_test && desc.StencilWriteMask != 0 &&
                                 (draw_identity::stencil_ops_may_write(desc.FrontFace) ||
                                  draw_identity::stencil_ops_may_write(desc.BackFace));
}

draw_pipeline inspect_pipeline(ID3D11DeviceContext *context, bool predication) {
    draw_pipeline pipeline;
    pipeline.predication = predication;
    ID3D11RenderTargetView *render_targets[D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT]{};
    ComPtr<ID3D11DepthStencilView> depth_stencil;
    context->OMGetRenderTargets(static_cast<UINT>(std::size(render_targets)), render_targets, &depth_stencil);
    pipeline.render_targets = bound_slots(render_targets);
    inspect_depth_stencil(context, depth_stencil.Get(), pipeline);

    ComPtr<ID3D11Device> device;
    context->GetDevice(&device);
    const auto level = device->GetFeatureLevel();
    if (level >= D3D_FEATURE_LEVEL_11_0) {
        pipeline.inspected_uav_slots = level >= D3D_FEATURE_LEVEL_11_1 ? D3D11_1_UAV_SLOT_COUNT :
                                      D3D11_PS_CS_UAV_REGISTER_COUNT;
        ID3D11UnorderedAccessView *uavs[D3D11_1_UAV_SLOT_COUNT]{};
        context->OMGetRenderTargetsAndUnorderedAccessViews(0, nullptr, nullptr, 0, pipeline.inspected_uav_slots, uavs);
        pipeline.output_uavs = bound_slots(uavs);
    }
    ID3D11Buffer *stream_output[D3D11_SO_BUFFER_SLOT_COUNT]{};
    context->SOGetTargets(static_cast<UINT>(std::size(stream_output)), stream_output);
    pipeline.stream_output = bound_slots(stream_output);
    return pipeline;
}

void describe_surface(const D3D11_TEXTURE2D_DESC &desc, DXGI_FORMAT view_format, pixel_capture &capture) {
    capture.resource_format = desc.Format;
    capture.view_format = view_format;
    capture.samples = desc.SampleDesc.Count;
    capture.target_width = desc.Width;
    capture.target_height = desc.Height;
}

bool configure_surface_bytes(pixel_capture &capture, bool full_target) {
    DXGI_FORMAT typeless_format;
    unsigned bytes_per_pixel = 4;
    switch (capture.view_format) {
    case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB:
    case DXGI_FORMAT_R8G8B8A8_UNORM:
        typeless_format = DXGI_FORMAT_R8G8B8A8_TYPELESS;
        capture.layout = "rgba8";
        break;
    case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
    case DXGI_FORMAT_B8G8R8A8_UNORM:
        typeless_format = DXGI_FORMAT_B8G8R8A8_TYPELESS;
        capture.layout = "bgra8";
        break;
    case DXGI_FORMAT_R16G16B16A16_FLOAT:
        typeless_format = DXGI_FORMAT_R16G16B16A16_TYPELESS;
        capture.layout = "rgba16f";
        bytes_per_pixel = 8;
        break;
    default: return false;
    }
    if (capture.resource_format != capture.view_format && capture.resource_format != typeless_format) return false;
    capture.srgb = capture.view_format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB ||
                   capture.view_format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
    capture.width = full_target ? capture.target_width : std::min(capture.target_width, pixel_edge_limit);
    capture.height = full_target ? capture.target_height : std::min(capture.target_height, pixel_edge_limit);
    capture.x = (capture.target_width - capture.width) / 2;
    capture.y = (capture.target_height - capture.height) / 2;
    capture.row_bytes = capture.width * bytes_per_pixel;
    return true;
}

bool create_staging(ID3D11DeviceContext *context, pixel_capture &capture, bool try_stacked_pair = false) {
    D3D11_TEXTURE2D_DESC staging{};
    staging.Width = capture.width;
    staging.Height = capture.height;
    staging.MipLevels = staging.ArraySize = 1;
    // D3D11 copies compatible typed and typeless formats within one DXGI family.
    staging.Format = capture.view_format;
    staging.SampleDesc.Count = 1;
    staging.Usage = D3D11_USAGE_STAGING;
    staging.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Device> device;
    context->GetDevice(&device);
    // A fan draw copies the same crop twice. Separate rows preserve draw order
    // and allow a single nonblocking Map to retrieve both snapshots.
    if (try_stacked_pair) {
        staging.Height = 2 * capture.height;
        if (SUCCEEDED(device->CreateTexture2D(&staging, nullptr, &capture.before))) {
            capture.stacked_pair = true;
            return true;
        }
        staging.Height = capture.height;
    }
    if (FAILED(device->CreateTexture2D(&staging, nullptr, &capture.before)) ||
        (!capture.terminal && FAILED(device->CreateTexture2D(&staging, nullptr, &capture.after)))) {
        capture.before.Reset();
        capture.after.Reset();
        return false;
    }
    return true;
}

bool plain_surface(const D3D11_TEXTURE2D_DESC &desc) {
    return desc.ArraySize == 1 && desc.MipLevels == 1 && desc.MiscFlags == 0;
}

void copy_crop(ID3D11DeviceContext *context, ID3D11Texture2D *source, ID3D11Texture2D *destination,
               const pixel_capture &capture, unsigned destination_y = 0) {
    const D3D11_BOX box{capture.x, capture.y, 0, capture.x + capture.width, capture.y + capture.height, 1};
    context->CopySubresourceRegion(destination, 0, 0, destination_y, 0, source, 0, &box);
}

void identify_surface(pixel_capture &capture, ID3D11Texture2D *texture, ID3D11RenderTargetView *view = nullptr) {
    auto &ids = draw_identity::session_ids();
    std::lock_guard lock(ids.gate);
    capture.identity_resource_id = ids.identify(texture);
    capture.identity_view_id = ids.identify(view);
}

const char *stage_pixels(api::command_list *list, ID3D11DeviceContext *context, const draw_arguments &args,
                         const std::bitset<slots> &used_ps_slots, pixel_capture &capture,
                         ComPtr<ID3D11RenderTargetView> target = {}, std::array<unsigned, 2> full_size = {},
                         bool requested_pair = false) {
    if (!args.count || !args.instances) return "unsupported_draw_arguments";
    if (context->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE) return "unsupported_context";
    const bool fan = bool(target);
    std::optional<dp::conditional_refs> frozen_refs;
    if (capture.conditional_pair) {
        capture.conditional_inventory.emplace();
        conditional_input::inspect(context,*capture.conditional_inventory,frozen_refs.emplace());
    } else if (capture.packet_selected && !capture.alpha_witness) {
        try {
            capture.packet_inputs = dp::input_inventory(context, args.indexed, used_ps_slots);
        } catch (const std::exception &) {}
    }
    // D3D11 also applies the predicate to copy commands.
    const bool predication = has_predication(context);
    if (whole_tower || fan || requested_pair) capture.pipeline = inspect_pipeline(context, predication);
    if (predication) return "unsupported_predication";

    if (!target) context->OMGetRenderTargets(1, &target, nullptr);
    if (!target) return "missing_rt0";
    D3D11_RENDER_TARGET_VIEW_DESC view{};
    target->GetDesc(&view);
    capture.view_format = view.Format;
    ComPtr<ID3D11Resource> resource;
    ComPtr<ID3D11Texture2D> texture;
    target->GetResource(&resource);
    if (FAILED(resource.As(&texture))) return "unsupported_rt0_resource";
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    describe_surface(desc, view.Format, capture);
    if (requested_pair) identify_surface(capture, texture.Get(), target.Get());
    if (desc.SampleDesc.Count != 1 || desc.SampleDesc.Quality != 0) return "unsupported_rt0_samples";
    if (view.ViewDimension != D3D11_RTV_DIMENSION_TEXTURE2D || view.Texture2D.MipSlice != 0 ||
        !plain_surface(desc)) return "unsupported_rt0_subresource";
    if (full_size[0] && (desc.Width != full_size[0] || desc.Height != full_size[1]))
        return "full_extent_rt0_geometry_mismatch";
    if (!configure_surface_bytes(capture, full_size[0] != 0)) return "unsupported_rt0_format";
    if (capture.burst_packet) {
        const size_t planes=size_t(capture.row_bytes)*capture.height*2;
        if (planes>capture.burst_bundle_limit) return "burst_queue_full";
        const auto available=capture.burst_bundle_limit-planes;
        capture.burst_queue_limited=available<capture.burst_packet_limit;
        capture.burst_packet_limit=std::min(available,capture.burst_packet_limit);
    }
    if (!create_staging(context, capture, fan)) return "staging_create_failed";
    ComPtr<ID3D11Resource> stencil_source;
    ComPtr<ID3D11Texture2D> stencil_after;

    if (capture.packet_selected && capture.packet_status.empty()) {
        try {
            const auto &p = *capture.pipeline;
            if (capture.conditional_pair) {
                const auto &inv=*capture.conditional_inventory;
                if (!inv.error.empty()) throw std::runtime_error(inv.error);
                if (!inv.unsupported.empty()) throw std::runtime_error(inv.unsupported);
                dp::need(inv.complete,"conditional_inventory_incomplete");
                dp::need(inv.vs_id==capture.conditional_vs && inv.ps_id==capture.conditional_ps,"conditional_shader_changed");
            }
            dp::need(p.render_targets.to_ulong() == 1 && p.stream_output.none() && p.output_uavs.none() &&
                     (capture.alpha_witness || (!p.depth_may_write && (capture.stencil_diagnostic || !p.stencil_may_write))),
                     "unsupported_output_bindings_or_writes");
            dp::need(capture.view_format == DXGI_FORMAT_R16G16B16A16_FLOAT, "requires_linear_rgba16f");
            dp::header h;
            h.sequence = static_cast<UINT>(capture.sequence);
            h.width = desc.Width; h.height = desc.Height;
            h.x = capture.x; h.y = capture.y; h.w = capture.width; h.h = capture.height;
            h.indexed = args.indexed; h.count = args.count; h.instances = args.instances;
            h.first = args.first_element; h.base = args.base_vertex; h.firstInstance = args.first_instance;
            dp::packet_readbacks readbacks;
            if (capture.private_pair) readbacks.staging_limit = (capture.multi_pair ? 8u : 32u) * 1024 * 1024;
            if (capture.conditional_pair) {
                readbacks.staging_limit=conditional_input::byte_limit;
                readbacks.raw_only=true;
            }
            if (capture.stencil_diagnostic) {
                const auto &inv=*capture.conditional_inventory;
                dp::need(p.stencil_may_write && inv.depth && frozen_refs->depth,"stencil_write_not_observed");
                ComPtr<ID3D11DepthStencilState> state;
                context->OMGetDepthStencilState(&state,&capture.stencil_reference);
                dp::need(state!=nullptr,"stencil_state_missing");
                state->GetDesc(&capture.stencil_state.emplace());
                auto &ids=draw_identity::session_ids();
                {std::lock_guard lock(ids.gate); capture.stencil_state_id=ids.identify(state.Get());}
                dp::need(capture.stencil_state_id!=0,"stencil_state_identity_missing");
                const auto &t=*inv.depth;
                capture.stencil_post_size=t.bytes;
                dp::need(t.desc.Width==desc.Width && t.desc.Height==desc.Height && t.bytes_known &&
                         t.bytes<=conditional_input::byte_limit && inv.bytes<=conditional_input::byte_limit-t.bytes,
                         "conditional_post_stencil_budget");
                // Measure the complete encode, including full buffer resource copies,
                // before creating a single private input staging resource.
                dp::packet_readbacks plan;
                plan.raw_only=true;
                std::vector<dp::packet_texture_input> measured_inputs;
                dp::capture_device dry(context,&plan,&measured_inputs,false,&*frozen_refs);
                dry.measure_only=true;
                dry.out.budget=conditional_input::byte_limit-t.bytes;
                dry.encode(h);
                frozen_refs->checked=0;
                capture.stencil_planned_staging=plan.staging_bytes;
                capture.stencil_planned_packet=plan.packet_byte_bound(dry.out.data.size());
                capture.stencil_preflight_complete=true;
                dp::need(capture.stencil_planned_staging<=conditional_input::byte_limit-t.bytes &&
                         capture.stencil_planned_packet<=conditional_input::byte_limit-t.bytes, "stencil_all_inputs_budget");
                frozen_refs->depth->GetResource(&stencil_source);
                auto copy=t.desc; copy.Usage=D3D11_USAGE_STAGING; copy.BindFlags=copy.MiscFlags=0;
                copy.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
                ComPtr<ID3D11Device> dev; context->GetDevice(&dev);
                dp::hr(dev->CreateTexture2D(&copy,nullptr,&stencil_after),"post_stencil_staging_create");
                readbacks.staging_limit-=t.bytes;
            }
            if (capture.burst_packet) {
                dp::need(capture.burst_packet_limit >= sizeof(dp::header), "burst_frame_packet_budget");
                readbacks.staging_limit = capture.burst_packet_limit;
            }
            dp::capture_device snapshot(context, capture.alpha_witness || capture.private_pair ? &readbacks : nullptr,
                                        capture.private_pair ? &capture.private_textures : nullptr, capture.multi_pair, frozen_refs ? &*frozen_refs : nullptr);
            if (capture.multi_pair || capture.conditional_pair) snapshot.out.budget = readbacks.staging_limit;
            if (capture.stencil_diagnostic) snapshot.source_copies=&capture.stencil_input_copies;
            snapshot.encode(h);
            if (capture.stencil_diagnostic) {
                dp::header recorded{};
                dp::need(snapshot.out.data.size()>=sizeof(recorded),"stencil_header_incomplete");
                std::memcpy(&recorded,snapshot.out.data.data(),sizeof(recorded));
                dp::need(recorded.stencilRef==capture.stencil_reference && dp::same_stencil_state(recorded.depth,*capture.stencil_state),
                         "stencil_state_changed");
            }
            if (capture.private_pair)
                dp::need(readbacks.packet_byte_bound(snapshot.out.data.size()) <= readbacks.staging_limit, "private_packet_budget");
            capture.packet_bytes = std::move(snapshot.out.data);
            if (capture.alpha_witness || capture.private_pair) capture.packet_staging.emplace(std::move(readbacks));
            if (stencil_after) {
                dp::writer empty;
                auto &post=capture.stencil_staging.emplace();
                post.raw_only=true;
                post.add(empty,stencil_after.Get(),0,0,desc.Width*4,desc.Height);
            }
            capture.packet_status = "staged";
        } catch (const std::exception &error) {
            if (capture.stencil_diagnostic) {
                capture.packet_bytes.clear();
                capture.packet_staging.reset();
                capture.stencil_staging.reset();
            }
            capture.packet_status = error.what();
        }
    }

    // ReShade 6.8's D3D11 command list calls the underlying context directly.
    // Returning true after this forward suppresses the wrapper's duplicate draw.
    copy_crop(context, texture.Get(), capture.before.Get(), capture);
    if (args.indexed) {
        list->draw_indexed(args.count, args.instances, args.first_element, args.base_vertex, args.first_instance);
    } else {
        list->draw(args.count, args.instances, args.first_element, args.first_instance);
    }
    capture.forwarded = true;
    if (capture.stencil_staging && capture.packet_status=="staged")
        context->CopyResource(stencil_after.Get(),stencil_source.Get());
    if (capture.stacked_pair)
        copy_crop(context, texture.Get(), capture.before.Get(), capture, capture.height);
    else
        copy_crop(context, texture.Get(), capture.after.Get(), capture);
    if (whole_tower || fan || requested_pair) capture.identity = {std::move(texture), std::move(target)};
    return "staged";
}

const char *stage_terminal(api::command_list *list, api::swapchain *swapchain, pixel_capture &capture,
                           std::array<unsigned, 2> full_size = {}, bool requested_pair = false) {
    if (!list) return "missing_present_context";
    auto *context = reinterpret_cast<ID3D11DeviceContext *>(list->get_native());
    if (!context) return "unsupported_present_context";
    // ReShade 6.8 protects this immediate context for the DXGI present event.
    // Confirm that protection is active before touching it from the Present thread.
    native_draw_scope native_scope(context, true);
    if (!native_scope.protected_context()) return "unsupported_present_context_threading";
    if (context->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE) return "unsupported_present_context";
    if (has_predication(context)) return "unsupported_present_predication";
    capture.back_buffer_index = swapchain->get_current_back_buffer_index();
    const auto back_buffer = swapchain->get_back_buffer(capture.back_buffer_index);
    auto *resource = reinterpret_cast<ID3D11Resource *>(back_buffer.handle);
    if (!resource) return "missing_swapchain_buffer";
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(resource->QueryInterface(IID_PPV_ARGS(&texture)))) return "unsupported_swapchain_resource";
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    describe_surface(desc, desc.Format, capture);
    if (requested_pair) identify_surface(capture, texture.Get());
    if (desc.SampleDesc.Count != 1 || desc.SampleDesc.Quality != 0) return "unsupported_swapchain_samples";
    if (!plain_surface(desc)) return "unsupported_swapchain_subresource";
    if (full_size[0] && (desc.Width != full_size[0] || desc.Height != full_size[1]))
        return "full_extent_swapchain_geometry_changed";
    if (!configure_surface_bytes(capture, full_size[0] != 0)) return "unsupported_swapchain_format";
    if (!create_staging(context, capture)) return "staging_create_failed";
    copy_crop(context, texture.Get(), capture.before.Get(), capture);
    capture.identity.texture = std::move(texture);
    return "staged";
}

bool supported_fan_rt0(DXGI_FORMAT format) {
    return format == DXGI_FORMAT_R16G16B16A16_FLOAT ||
           format == DXGI_FORMAT_R8G8B8A8_UNORM || format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB ||
           format == DXGI_FORMAT_B8G8R8A8_UNORM || format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB;
}

void observe_fan_draw(const draw &row, DXGI_FORMAT view_format) {
    ++fan_identified_draws;
    for (const auto &match : row.matches) {
        const auto found = std::find_if(fan_observations.begin(), fan_observations.end(), [&](const auto &entry) {
            const auto &a = entry.blend;
            const auto &b = row.blend;
            return entry.texture == match.texture && entry.slot == match.slot && entry.view_format == view_format &&
                   a.BlendEnable == b.BlendEnable && a.SrcBlend == b.SrcBlend && a.DestBlend == b.DestBlend &&
                   a.BlendOp == b.BlendOp && a.RenderTargetWriteMask == b.RenderTargetWriteMask;
        });
        if (found != fan_observations.end()) ++found->count;
        else if (fan_observations.size() < fan_observation_limit) {
            fan_observations.push_back({match.texture, match.slot, row.blend, view_format});
        } else ++fan_observations_dropped;
    }
}

bool record_fan_or_tower(api::command_list *list, ID3D11DeviceContext *context, const native_draw_scope &native_scope,
                const draw_arguments &args, const std::bitset<slots> &used_slots, unsigned interval, size_t ordinal,
                bool reflected, bool tower) {
    if (used_slots.none()) return false;

    std::array<ComPtr<ID3D11Resource>, slots> resources;
    unsigned bound_views = 0;
    for (unsigned first = 0; first < slots; ) {
        if (!used_slots.test(first)) { ++first; continue; }
        unsigned end = first + 1;
        while (end < slots && used_slots.test(end)) ++end;
        ID3D11ShaderResourceView *views[slots];
        context->PSGetShaderResources(first, end - first, views);
        for (unsigned i = first; i < end; ++i) {
            ComPtr<ID3D11ShaderResourceView> view;
            view.Attach(views[i - first]);
            if (!view) continue;
            ++bound_views;
            view->GetResource(&resources[i]);
        }
        first = end;
    }

    draw row{args, reflected, bound_views, GetCurrentThreadId(), {}, {}, ordinal};
    std::unique_lock lock(gate);
    if (!recording || immediate != list || presents != interval || (!fan_active && !tower)) return false;
    const auto &known = tower ? textures : fan_textures;
    for (unsigned slot = 0; slot < slots; ++slot) {
        if (!resources[slot]) continue;
        const auto found = known.find(reinterpret_cast<uint64_t>(resources[slot].Get()));
        if (found != known.end() && (!tower || (tower_ground::textures & (1u << found->second))))
            row.matches.push_back({slot, found->second});
    }
    if (row.matches.empty()) return false;
    lock.unlock();

    row.blend = read_blend(context);
    ComPtr<ID3D11RenderTargetView> target;
    context->OMGetRenderTargets(1, &target, nullptr);
    D3D11_RENDER_TARGET_VIEW_DESC view{};
    if (target) target->GetDesc(&view);
    if (tower) {
        lock.lock();
        if (recording && immediate == list && presents == interval)
            record_tower_operation(lock, list, context, target.Get(), native_scope, row, view.Format, interval);
        return false;
    }
    const auto used = texture_mask(row);
    const bool coverage = used & (1u << fan_coverage_texture);
    const bool lightning = used & (1u << fan_lightning_texture);
    const bool supplemental_add = used & (1u << fan_add_texture);
    const bool screen = rgb_blend_consistent(row.blend, true);
    const bool over = alpha_over(row.blend);
    const bool add = rgb_blend_consistent(row.blend, false);
    const bool full_rgb = (row.blend.RenderTargetWriteMask & rgb_write_mask) == rgb_write_mask;

    lock.lock();
    if (!recording || immediate != list || presents != interval || !fan_active) return false;
    if (operation_mode) {
        if (coverage || lightning || supplemental_add)
            record_operation(lock, list, context, target.Get(), native_scope, args, row, view.Format, coverage,
                             lightning, supplemental_add,
                             unsigned(coverage) + unsigned(lightning) + unsigned(supplemental_add) == 1 &&
                             (coverage ? over : (lightning ? screen : add)) && full_rgb, interval);
        return false;
    }
    observe_fan_draw(row, view.Format);
    if (!coverage && !lightning && !supplemental_add) return false;
    if (unsigned(coverage) + unsigned(lightning) + unsigned(supplemental_add) != 1 ||
        !native_scope.known_threading() || !(supplemental_add ? add : (screen || over || add)) ||
        !full_rgb || !supported_fan_rt0(view.Format)) {
        ++fan_rejected_draws;
        return false;
    }

    const unsigned first = coverage ? 0 : (lightning ? fan_coverage_slots : fan_add_begin);
    const unsigned count = coverage ? fan_coverage_slots : (lightning ? fan_lightning_slots : fan_add_slots);
    const auto *role = coverage ? "fan_coverage" : (lightning ? "fan_lightning" : "fan_decal_add");
    const auto match = first_open_capture(first, count, role, fan_budget_dropped);
    if (match.index < 0) return false;
    auto &entry = pixel_captures[match.index];
    entry.sequence = ordinal;
    pixel_capture capture;
    capture.sequence = ordinal;
    capture.rule = match.rule;
    capture.fan_expected_state = view.Format == DXGI_FORMAT_R16G16B16A16_FLOAT &&
                                 (coverage ? over : (lightning ? screen : add));
    if (full_sequence_size[0] && !capture.fan_expected_state) {
        entry = {};
        if (!first_fan_stage_failure) first_fan_stage_failure = "full_extent_unexpected_fan_blend_or_format";
        ++fan_rejected_draws;
        return false;
    }
    if (sequence_witness_armed && coverage) {
        capture.packet_selected = capture.alpha_witness = true;
        if (!capture.fan_expected_state || row.blend.SrcBlend != D3D11_BLEND_SRC_ALPHA ||
            row.blend.SrcBlendAlpha != D3D11_BLEND_ZERO || row.blend.DestBlendAlpha != D3D11_BLEND_INV_SRC_ALPHA ||
            row.blend.BlendOpAlpha != D3D11_BLEND_OP_ADD || row.blend.RenderTargetWriteMask != D3D11_COLOR_WRITE_ENABLE_ALL)
            capture.packet_status = "unsupported_coverage_alpha_equation";
    }
    if (fan_packet_requested && coverage && capture.fan_expected_state && !fan_packet_attempt_sequence) {
        // Coverage may precede lightning. Spend the packet budget once and
        // retain the payload only through this draw's own present.
        fan_packet_attempt_present = interval + 1;
        fan_packet_attempt_sequence = ordinal;
        capture.packet_selected = true;
    }
    if (fan_light_packets_requested && (lightning || supplemental_add) && (screen || add) &&
        view.Format == DXGI_FORMAT_R16G16B16A16_FLOAT) {
        auto &sequence = fan_light_packet_sequences[screen ? 0 : 1];
        if (!sequence) {
            sequence = ordinal;
            entry.packet_selected = capture.packet_selected = true;
        }
    }
    capture.producer_cookie = thread_cookie();
    const auto full_size = full_sequence_size;
    lock.unlock();
    capture.status = stage_pixels(list, context, args, used_slots, capture, std::move(target), full_size);
    const bool forwarded = capture.forwarded;
    lock.lock();
    if (recording && immediate == list && presents == interval && fan_active) {
        if (fan_packet_requested && capture.packet_selected && !capture.alpha_witness)
            fan_packet_attempt_detail = capture.packet_status.empty() ? capture.status : capture.packet_status;
        if (forwarded) {
            entry = std::move(capture);
            rows.push_back(std::move(row));
            ++fan_staged_draws[coverage ? 0 : (lightning ? 1 : 2)];
        } else {
            entry = {};
            if (!first_fan_stage_failure) first_fan_stage_failure = capture.status;
            ++fan_rejected_draws;
        }
    }
    lock.unlock();
    return forwarded;
}

// Detect a native draw callback that straddles an interval boundary. Its
// membership cannot be reconstructed from a later Present.
std::atomic<unsigned> active_fan_callbacks{0};
std::atomic<bool> retire_operation_after_draw{false};
void finish_retired_operation_after_draw();
struct counted_fan_callback {
    bool active = false;
    ~counted_fan_callback() {
        if (active && --active_fan_callbacks == 0 && retire_operation_after_draw.load())
            finish_retired_operation_after_draw();
    }
};
// Generic affine session: identify every draw of the recorded interval and
// replay those whose generic key the plugin selected. Rows are not retained.
bool record_generic(api::command_list *list, ID3D11DeviceContext *context, const native_draw_scope &native_scope,
                    const draw_arguments &args, ID3D11PixelShader *shader, unsigned interval) {
    std::shared_ptr<draw_identity::frame_cache> cache;
    {
        std::lock_guard lock(gate);
        if (!recording || immediate != list || presents != interval || !generic_operation_mode) return false;
        cache = generic_identity_cache;
    }
    if (!cache) return false;
    draw_identity::row id;
    draw row{args, true, 0, GetCurrentThreadId(), read_blend(context, &id), {}};
    ID3D11ShaderResourceView *views[slots]{};
    context->PSGetShaderResources(0, static_cast<UINT>(slots), views);
    try {
        draw_identity::capture(context, shader, views, *cache, id);
    } catch (const std::bad_alloc &) {
        draw_identity::set_incomplete(id, "identity_metadata_allocation_failed");
    }
    for (auto *view : views) if (view) view->Release();
    const auto key = generic_draw_key(row, id);
    const bool selected = generic_selected(key);
    {
        std::lock_guard lock(gate);
        auto &c = generic_frame_counters;
        if (id.incomplete_reason) {
            ++c.incomplete;
            if (generic_incomplete_reasons.size() < 16) ++generic_incomplete_reasons[id.incomplete_reason];
        }
        if (key) ++c.keyed;
        if (selected) ++c.matched;
        if (!generic_first_sampled && key && row.blend.BlendEnable && generic_first_blend_keys.size() < 48)
            generic_first_blend_keys.push_back(draw_key_text(key));
    }
    if (!selected) return false;
    ComPtr<ID3D11RenderTargetView> target;
    context->OMGetRenderTargets(1, &target, nullptr);
    std::unique_lock lock(gate);
    if (!recording || immediate != list || presents != interval || !generic_operation_mode) return false;
    record_generic_operation(lock, list, context, target.Get(), native_scope, args, interval);
    return false;
}

bool record(api::command_list *list, const draw_arguments &args) {
    counted_fan_callback callback;
    if (!recording.load()) {
        if (report_pending.load()) finish_report(list, false);
        return false;
    }
    unsigned interval;
    size_t ordinal;
    bool fan, tower, generic;
    unsigned pair_ordinal;
    std::shared_ptr<draw_identity::frame_cache> identity_frame;
    reference_draw_guard reference_guard;
    {
        std::lock_guard lock(gate);
        if (!recording || !immediate || list->get_device() != immediate->get_device()) return false;
        if (list != immediate) { ++deferred; return false; }
        if (operation_mode && reference_armed.load(std::memory_order_relaxed)) reference_guard.arm(list);
        if (args.indexed) ++indexed_count; else ++draw_count;
        if (generic_operation_mode) ++generic_frame_counters.calls;
        if (rows.size() >= max_rows && !generic_operation_mode) return false;
        fan = fan_active && !generic_operation_mode;
        tower = tower_operation_mode;
        generic = generic_operation_mode;
        pair_ordinal = requested_pair_ordinal;
        if (identity_cache) identity_frame = identity_cache;
        if (fan && fan_textures.empty()) return false;
        if (tower && textures.empty()) return false;
        if (tower && waiting_for_operation_trigger() && !tower_ground::could_match(args)) return false;
        if (fan || tower || generic) { ++active_fan_callbacks; callback.active = true; }
        ordinal = size_t(draw_count) + indexed_count;
        interval = presents;
    }
    auto *context = reinterpret_cast<ID3D11DeviceContext *>(list->get_native());
    native_draw_scope native_scope(context, pixel_capture_enabled);
    ComPtr<ID3D11PixelShader> shader;
    context->PSGetShader(&shader, nullptr, nullptr);
    std::bitset<slots> used_slots;
    bool reflected;
    {
        std::lock_guard lock(gate);
        const auto found = shader_slots.find(reinterpret_cast<uint64_t>(shader.Get()));
        reflected = found != shader_slots.end();
        if (reflected) used_slots = found->second;
        else if ((fan || tower) && recording && presents == interval) {
            if (fan) ++fan_unreflected_draws;
            // Unknown shader bytecode cannot prove which bound PS resources
            // are unused. An exact fan texture match must fail this take.
            if (operation_mode && shader) used_slots.set();
        }
    }
    if (generic) return record_generic(list, context, native_scope, args, shader.Get(), interval);
    if (fan || tower) return record_fan_or_tower(list, context, native_scope, args, used_slots, interval, ordinal, reflected, tower);
    std::optional<draw_identity::row> identity_row;
    if (identity_frame) identity_row.emplace();
    draw row{args, reflected, 0, GetCurrentThreadId(),
             read_blend(context, identity_row ? &*identity_row : nullptr), {}};
    row.draw_ordinal = ordinal;
    std::array<ComPtr<ID3D11Resource>, slots> resources;
    ID3D11ShaderResourceView *views[slots]{};
    context->PSGetShaderResources(0, static_cast<UINT>(slots), views);
    if (identity_row) {
        // ReShade reports D3D11 DrawAuto as Draw(0, 0, 0, 0). Its effective
        // geometry count is unknown without reading the stream-output state.
        if (!args.indexed && !args.count && !args.instances && !args.first_element && !args.first_instance)
            draw_identity::set_incomplete(*identity_row, "automatic_draw_arguments_unavailable");
        try {
            draw_identity::capture(context, shader.Get(), views, *identity_frame, *identity_row);
        } catch (const std::bad_alloc &) {
            draw_identity::set_incomplete(*identity_row, "identity_metadata_allocation_failed");
        }
    }
    for (unsigned slot = 0; slot < slots; ++slot) {
        ComPtr<ID3D11ShaderResourceView> view;
        view.Attach(views[slot]);
        if (!view) continue;
        ++row.bound_views;
        // The identity binding budget also bounds supplementary legacy
        // texture matches in this report. Complete rows still cover all slots.
        const bool recorded_slot = !identity_row ||
            (!identity_row->ps_srvs.empty() && slot <= identity_row->ps_srvs.back().slot);
        if (recorded_slot && used_slots.test(slot)) view->GetResource(&resources[slot]);
    }
    std::unique_lock lock(gate);
    if (!recording || immediate != list || presents != interval || rows.size() >= max_rows) return false;
    for (unsigned slot = 0; slot < slots; ++slot) {
        if (!resources[slot]) continue;
        const auto found = textures.find(reinterpret_cast<uint64_t>(resources[slot].Get()));
        if (found != textures.end()) row.matches.push_back({slot, found->second});
    }
    if (identity_row) {
        row.multi_key = observed_draw_key(row, *identity_row);
        row.generic_key = generic_draw_key(row, *identity_row);
        if (row.blend.SrcBlend == D3D11_BLEND_SRC_ALPHA) row.key = row.multi_key;
        identity_rows.push_back(std::move(*identity_row));
    }
    capture_match match;
    const bool key_request = requested_draw_key != 0;
    if (requested_multi.count) {
        if (ordinal != rows.size() + 1) key_order_uncertain = true;
        if (requested_multi.contains(row.multi_key)) {
            const auto slot = multi_matches++;
            if (!key_order_uncertain && ordinal <= max_rows && slot < max_multi_pairs) {
                multi_commands[slot] = multi_command_epoch.load(std::memory_order_relaxed);
                match = {int(slot), "bounded_matching_session_keys"};
            }
        }
    } else if (key_request) {
        if (ordinal != rows.size() + 1) key_order_uncertain = true;
        if (!key_order_uncertain && !matched_key_ordinal && (requested_conditional ? row.multi_key : row.key) == requested_draw_key && ordinal <= max_rows) {
            matched_key_ordinal = static_cast<unsigned>(ordinal);
            match = {requested_pair_index, "first_matching_session_draw_key"};
        }
    } else if (pair_ordinal) {
        if (ordinal == pair_ordinal) match = {requested_pair_index, "requested_direct_draw_ordinal"};
    } else if (!identity_frame) {
        match = select_capture(row, rows.size() + 1);
    }
    const bool packet_candidate = !identity_frame && draw_packet_enabled && match.index >= 0 && matches_packet_layer(row) &&
        std::none_of(pixel_captures.begin(), pixel_captures.end(), [](const auto &p) { return p.packet_selected; });
    rows.push_back(std::move(row));
    if (match.index < 0 || pixel_captures[match.index].sequence != 0) return false;
    auto &entry = pixel_captures[match.index];
    pixel_capture capture;
    const bool selecting_pair = key_request || pair_ordinal != 0 || requested_multi.count != 0;
    capture.sequence = selecting_pair ? ordinal : rows.size();
    capture.rule = match.rule;
    entry.sequence = capture.sequence;
    entry.rule = capture.rule;
    entry.conditional_pair = capture.conditional_pair = selecting_pair && requested_conditional;
    entry.stencil_diagnostic = capture.stencil_diagnostic = selecting_pair && requested_stencil_diagnostic;
    entry.private_pair = capture.private_pair = selecting_pair && (requested_pair_packet || requested_conditional);
    entry.multi_pair = capture.multi_pair = requested_multi.count != 0;
    if (burst_collecting) {
        if (GetCurrentThreadId() != arm_present_thread) {
            entry.status = "burst_producer_thread_mismatch";
            return false;
        }
        capture.burst_packet = true;
        capture.burst_packet_limit = burst_packet_left;
        capture.burst_bundle_limit = burst_queue_left;
    }
    entry.packet_selected = capture.packet_selected = packet_candidate || capture.private_pair;
    if (!native_scope.known_threading()) {
        entry.status = "unsupported_context_threading";
        return false;
    }
    const bool identity_missing=capture.conditional_pair &&
        (identity_rows.empty() || identity_rows.back().incomplete_reason || !identity_rows.back().vs_id || !identity_rows.back().ps_id);
    if (capture.conditional_pair && !identity_missing) {
        capture.conditional_vs=identity_rows.back().vs_id; capture.conditional_ps=identity_rows.back().ps_id;
    }
    if (identity_missing || (selecting_pair && active_graphics_queries(list))) {
        if (capture.conditional_pair) {
            entry.conditional_inventory.emplace();
            dp::conditional_refs observed;
            conditional_input::inspect(context,*entry.conditional_inventory,observed);
        }
        entry.status = identity_missing ? "conditional_draw_identity_incomplete" : "unsupported_active_graphics_query";
        return false;
    }
    capture.producer_cookie = thread_cookie();
    lock.unlock();
    const auto start_us=capture.conditional_pair ? conditional_input::clock_us() : 0;
    capture.status = stage_pixels(list, context, args, used_slots, capture, {}, {}, selecting_pair);
    if (capture.conditional_pair) capture.conditional_stage_us=conditional_input::clock_us()-start_us;
    const bool forwarded = capture.forwarded;
    lock.lock();
    if (recording && immediate == list && presents == interval) {
        if (capture.burst_packet) {
            size_t bytes=0;
            if (capture.packet_staging) {
                const auto &staging=*capture.packet_staging;
                bytes=std::max(staging.staging_bytes,staging.packet_byte_bound(capture.packet_bytes.size()));
                burst_packet_left-=std::min(bytes,burst_packet_left);
            } else if ((capture.status && !std::strcmp(capture.status,"burst_queue_full")) ||
                       (capture.burst_queue_limited && capture.packet_status.find("budget")!=std::string::npos))
                burst_queue_full=true;
            if (capture.before) bytes+=size_t(capture.row_bytes)*capture.height*2;
            burst_queue_left-=std::min(bytes,burst_queue_left);
        }
        entry = std::move(capture);
    }
    lock.unlock();
    return forwarded;
}
bool on_draw(api::command_list *c, uint32_t n, uint32_t instances, uint32_t first_vertex, uint32_t first_instance) {
    return record(c, {false, n, instances, first_vertex, 0, first_instance});
}
bool on_indexed(api::command_list *c, uint32_t n, uint32_t instances, uint32_t first_index, int32_t base_vertex,
                uint32_t first_instance) {
    return record(c, {true, n, instances, first_index, base_vertex, first_instance});
}

std::string host_name() {
    return module_path().filename().u8string();
}

// Publish only completed files. Keeping the temporary file on the same volume
// makes the rename atomic, and omitting REPLACE_EXISTING protects previous reports.
enum class file_publication { complete, failed, cleanup_failed };

bool write_file_bytes(HANDLE file, std::string_view data) {
    if (data.size() > MAXDWORD) return false;
    DWORD written = 0;
    return WriteFile(file, data.data(), static_cast<DWORD>(data.size()), &written, nullptr) && written == data.size();
}

bool remove_open_file(HANDLE file) {
    FILE_DISPOSITION_INFO disposition{TRUE};
    return SetFileInformationByHandle(file, FileDispositionInfo, &disposition, sizeof(disposition));
}

template<class Write>
file_publication publish_generated(const std::wstring &path, Write write, HANDLE *retained_file = nullptr) {
    const auto tmp = path + L".part." + std::to_wstring(GetCurrentProcessId());
    const DWORD access = GENERIC_WRITE | (retained_file ? DELETE : 0);
    const DWORD share = retained_file ? FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE : 0;
    HANDLE file = CreateFileW(tmp.c_str(), access, share, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return file_publication::failed;
    const auto discard = [&] {
        const bool removed_by_handle = retained_file && remove_open_file(file);
        CloseHandle(file);
        const bool removed = retained_file ? removed_by_handle : DeleteFileW(tmp.c_str()) != FALSE;
        return removed ? file_publication::failed : file_publication::cleanup_failed;
    };
    bool wrote;
    try {
        wrote = write(file);
    } catch (...) {
        if (discard() == file_publication::cleanup_failed) return file_publication::cleanup_failed;
        throw;
    }
    if (!wrote) return discard();
    if (!retained_file) CloseHandle(file);
    if (MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_WRITE_THROUGH)) {
        if (retained_file) *retained_file = file;
        return file_publication::complete;
    }
    if (retained_file) return discard();
    return DeleteFileW(tmp.c_str()) ? file_publication::failed : file_publication::cleanup_failed;
}

bool publish_new(const std::wstring &path, const std::string &data, HANDLE *retained_file = nullptr) {
    return publish_generated(path, [&](HANDLE file) { return write_file_bytes(file, data); }, retained_file) ==
           file_publication::complete;
}

enum class staging_result { copied, busy, failed };

void copy_mapped_plane(std::string &output, const char *source, unsigned pitch, unsigned row_bytes, unsigned height) {
    const size_t bytes = size_t(row_bytes) * height;
    if (pitch == row_bytes) {
        output.assign(source, bytes);
        return;
    }
    output.clear();
    output.reserve(bytes);
    for (unsigned y = 0; y < height; ++y)
        output.append(source + size_t(y) * pitch, row_bytes);
}

staging_result read_staging(ID3D11DeviceContext *context, ID3D11Texture2D *texture, unsigned row_bytes,
                            unsigned height, unsigned map_flags, std::string &data, std::string *second = nullptr) {
    D3D11_MAPPED_SUBRESOURCE mapped{};
    const HRESULT mapped_result = context->Map(texture, 0, D3D11_MAP_READ, map_flags, &mapped);
    if (mapped_result == DXGI_ERROR_WAS_STILL_DRAWING) return staging_result::busy;
    if (FAILED(mapped_result)) return staging_result::failed;
    bool valid = mapped.pData && mapped.RowPitch >= row_bytes;
    if (valid) {
        try {
            const auto *source = static_cast<const char *>(mapped.pData);
            copy_mapped_plane(data, source, mapped.RowPitch, row_bytes, height);
            if (second)
                copy_mapped_plane(*second, source + size_t(height) * mapped.RowPitch, mapped.RowPitch, row_bytes, height);
        } catch (const std::bad_alloc &) {
            valid = false;
        }
    }
    context->Unmap(texture, 0);
    return valid ? staging_result::copied : staging_result::failed;
}

const char *collect_planes(ID3D11DeviceContext *context, pixel_capture &capture, unsigned flags, pixel_planes &planes) {
    if (planes.before.empty()) {
        const auto result = read_staging(context, capture.before.Get(), capture.row_bytes, capture.height,
                                         flags, planes.before, capture.stacked_pair ? &planes.after : nullptr);
        if (result == staging_result::busy) return nullptr;
        if (result == staging_result::failed) return "staging_read_failed";
    }
    if (!capture.terminal && planes.after.empty()) {
        const auto result = read_staging(context, capture.after.Get(), capture.row_bytes, capture.height, flags, planes.after);
        if (result == staging_result::busy) return nullptr;
        if (result == staging_result::failed) return "staging_read_failed";
    }
    return "captured";
}

std::wstring terminal_capture_path(const pixel_report &capture, const std::wstring &output_path) {
    return output_path + L".swapchain." + std::filesystem::path(capture.layout).wstring();
}

struct paired_capture_paths { std::wstring base, before, after; };

paired_capture_paths draw_capture_paths(const pixel_report &capture, const std::wstring &output_path) {
    const auto base = output_path + L".draw-" + std::to_wstring(capture.sequence);
    const std::wstring layout = std::filesystem::path(capture.layout).wstring();
    return {base, base + L".before." + layout, base + L".after." + layout};
}

unsigned count_rgb_changes(const pixel_report &capture, const pixel_planes &planes) {
    const size_t pixel_bytes = capture.row_bytes / capture.width;
    const size_t rgb_bytes = pixel_bytes * 3 / 4;
    unsigned changed = 0;
    for (size_t offset = 0; offset < planes.before.size(); offset += pixel_bytes) {
        if (std::memcmp(planes.before.data() + offset, planes.after.data() + offset, rgb_bytes) != 0) ++changed;
    }
    return changed;
}

template<class Publish>
void publish_capture_packet(pixel_report &capture, const std::wstring &base, Publish publish) {
    if (!capture.packet_selected || capture.packet_bytes.empty()) return;
    const auto packet_path = base + (capture.stencil_diagnostic ? L".stencil.packet" : capture.conditional_pair ? L".conditional.packet" : L".packet");
    if (publish(packet_path, capture.packet_bytes)) {
        capture.packet_file = std::filesystem::path(packet_path).filename().u8string();
        if (capture.alpha_witness) capture.witness_file_bytes = capture.packet_bytes.size();
        capture.packet_status = "captured";
    } else capture.packet_status = "packet_publish_failed";
    std::string{}.swap(capture.packet_bytes);
}

const char *publish_planes(pixel_report &capture, const pixel_planes &planes,
                           const std::wstring &output_path, bool count_fan_changes) {
    if (capture.terminal) {
        const auto path = terminal_capture_path(capture, output_path);
        if (GetFileAttributesW(output_path.c_str()) != INVALID_FILE_ATTRIBUTES ||
            GetFileAttributesW(path.c_str()) != INVALID_FILE_ATTRIBUTES) return "capture_files_exist";
        if (!publish_new(path, planes.before)) return "capture_publish_failed";
        capture.before_file = std::filesystem::path(path).filename().u8string();
        return "captured";
    }
    const auto [base, before_path, after_path] = draw_capture_paths(capture, output_path);
    if (GetFileAttributesW(output_path.c_str()) != INVALID_FILE_ATTRIBUTES ||
        GetFileAttributesW(before_path.c_str()) != INVALID_FILE_ATTRIBUTES ||
        GetFileAttributesW(after_path.c_str()) != INVALID_FILE_ATTRIBUTES) return "capture_files_exist";
    if (count_fan_changes) capture.rgb_changed_pixels = count_rgb_changes(capture, planes);
    HANDLE before_handle = INVALID_HANDLE_VALUE;
    if (!publish_new(before_path, planes.before, &before_handle)) return "capture_publish_failed";
    if (!publish_new(after_path, planes.after)) {
        // Delete only the file we created, even if its name has changed.
        const bool cleaned = remove_open_file(before_handle);
        CloseHandle(before_handle);
        return cleaned ? "capture_publish_failed" : "capture_cleanup_failed";
    }
    CloseHandle(before_handle);
    if (capture.multi_pair || capture.conditional_pair || (capture.private_pair && !capture.packet_bytes.empty())) {
        const auto sha256 = [](const std::string &data) {
            dp::shader_digest digest{};
            std::string hex;
            if (data.size() > UINT_MAX || !dp::hash_shader(data.data(), static_cast<UINT>(data.size()), digest)) return hex;
            constexpr char digits[] = "0123456789abcdef";
            for (const auto b : digest) { hex.push_back(digits[b >> 4]); hex.push_back(digits[b & 15]); }
            return hex;
        };
        if (!capture.packet_bytes.empty()) capture.packet_sha256 = sha256(capture.packet_bytes);
        capture.before_sha256 = sha256(planes.before);
        capture.after_sha256 = sha256(planes.after);
        if ((!capture.packet_bytes.empty() && capture.packet_sha256.empty()) || capture.before_sha256.empty() || capture.after_sha256.empty()) {
            capture.packet_bytes.clear();
            capture.packet_status = "private_input_hash_failed";
        }
        if (capture.stencil_diagnostic && !capture.packet_bytes.empty()) {
            const auto path=base+L".post.d24s8";
            capture.stencil_post_sha=sha256(capture.stencil_post_bytes);
            if (capture.stencil_post_bytes.empty() || capture.stencil_post_sha.empty() || !publish_new(path,capture.stencil_post_bytes)) {
                capture.packet_bytes.clear(); capture.packet_status="post_stencil_publish_failed";
            } else capture.stencil_post_file=std::filesystem::path(path).filename().u8string();
            std::string{}.swap(capture.stencil_post_bytes);
        }
    }
    publish_capture_packet(capture, base, [](const auto &path, const auto &data) { return publish_new(path, data); });
    capture.before_file = std::filesystem::path(before_path).filename().u8string();
    capture.after_file = std::filesystem::path(after_path).filename().u8string();
    return "captured";
}

const char *publish_pixels(ID3D11DeviceContext *context, pixel_capture &capture, unsigned map_flags,
                           const std::wstring &output_path, bool count_fan_changes, pixel_planes *defer = nullptr) {
    if (capture.private_pair && capture.packet_staging) {
        try {
            if (!capture.packet_staging->collect(context, capture.packet_bytes)) return nullptr;
        } catch (const std::exception &error) {
            capture.packet_status = error.what();
            capture.packet_bytes.clear();
        }
        capture.packet_staging.reset();
        if (capture.stencil_staging) return nullptr;
    }
    if (capture.stencil_staging) {
        try {
            if (!capture.stencil_staging->collect(context,capture.stencil_post_bytes)) return nullptr;
        } catch (const std::exception &error) {
            capture.packet_status=error.what(); capture.packet_bytes.clear(); capture.stencil_post_bytes.clear();
        }
        capture.stencil_staging.reset();
    }
    pixel_planes planes;
    const char *result = collect_planes(context, capture, map_flags, defer ? *defer : planes);
    if (defer) return result;
    return result && std::strcmp(result, "captured") == 0 ?
        publish_planes(capture, planes, output_path, count_fan_changes) : result;
}

void write_surface_fields(std::ostringstream &out, const pixel_report &capture) {
    out << "\"status\":" << std::quoted(capture.status)
        << ",\"resourceFormat\":" << capture.resource_format << ",\"viewFormat\":" << capture.view_format
        << ",\"sampleCount\":" << capture.samples << ",\"targetWidth\":" << capture.target_width
        << ",\"targetHeight\":" << capture.target_height << ",\"x\":" << capture.x << ",\"y\":" << capture.y
        << ",\"width\":" << capture.width << ",\"height\":" << capture.height << ",\"rowBytes\":" << capture.row_bytes;
    if (capture.layout) out << ",\"layout\":" << std::quoted(capture.layout) << ",\"srgb\":" << capture.srgb;
    if (capture.readback_thread) out << ",\"readbackThreadId\":" << capture.readback_thread;
    if (capture.resource_id) out << ",\"targetResourceId\":" << capture.resource_id << ",\"mipSlice\":0,\"arraySlice\":0";
    if (capture.view_id) out << ",\"targetViewId\":" << capture.view_id;
    if (capture.identity_resource_id) out << ",\"identityResourceId\":" << capture.identity_resource_id;
    if (capture.identity_view_id) out << ",\"identityViewId\":" << capture.identity_view_id;
}

template<size_t Size>
void write_bound_slots(std::ostringstream &out, const std::bitset<Size> &slots) {
    out << '[';
    const char *separator = "";
    for (size_t i = 0; i < Size; ++i) {
        if (!slots[i]) continue;
        out << separator << i;
        separator = ",";
    }
    out << ']';
}

void write_draw_pipeline(std::ostringstream &out, const draw_pipeline &pipeline) {
    out << ",\"pipelineConstraints\":{\"context\":\"immediate\",\"predicationBound\":" << pipeline.predication
        << ",\"colorTargetCount\":" << pipeline.render_targets.count() << ",\"colorTargetSlots\":";
    write_bound_slots(out, pipeline.render_targets);
    out << ",\"inspectedOutputUavSlots\":" << pipeline.inspected_uav_slots << ",\"outputUavSlots\":";
    write_bound_slots(out, pipeline.output_uavs);
    out << ",\"streamOutputSlots\":";
    write_bound_slots(out, pipeline.stream_output);
    out << ",\"depthStencil\":{\"bound\":" << pipeline.depth_stencil_bound
        << ",\"viewFormat\":" << pipeline.depth_stencil_format << ",\"viewFlags\":" << pipeline.depth_stencil_view_flags
        << ",\"defaultState\":" << pipeline.default_depth_stencil_state
        << ",\"depthTestEnabled\":" << pipeline.depth_test << ",\"stencilTestEnabled\":" << pipeline.stencil_test
        << ",\"depthMayWrite\":" << pipeline.depth_may_write << ",\"stencilMayWrite\":" << pipeline.stencil_may_write
        << "},\"notAssessed\":[\"activeQueries\",\"shaderResourceDependencies\",\"gamePostProcessing\"]}";
}

void write_pixel_capture(std::ostringstream &out, const pixel_report &capture, bool report_stage) {
    out << ",\"pixelCapture\":{";
    write_surface_fields(out, capture);
    if (std::strcmp(capture.status, "capture_crossed_present") == 0) out << ",\"forwarded\":null";
    else out << ",\"forwarded\":" << capture.forwarded;
    out << ",\"rtIndex\":0";
    if (report_stage) out << ",\"stage\":\"draw_rt0_before_after\"";
    if (capture.rule) out << ",\"captureRule\":" << std::quoted(capture.rule);
    if (capture.rgb_changed_pixels) out << ",\"rgbByteChangedPixels\":" << *capture.rgb_changed_pixels;
    if (capture.pipeline) write_draw_pipeline(out, *capture.pipeline);
    if (capture.alpha_witness) {
        const bool captured = !capture.packet_file.empty();
        out << ",\"alphaWitness\":{\"method\":\"isolated_packet_alpha_one_v1\",\"status\":"
            << std::quoted(captured ? "captured" : "unavailable");
        if (captured) out << ",\"file\":" << std::quoted(capture.packet_file) << ",\"bytes\":" << capture.witness_file_bytes;
        else out << ",\"detail\":" << std::quoted(capture.packet_status.empty() ? capture.status : capture.packet_status);
        out << '}';
    } else if (capture.packet_selected) {
        const char *status=capture.packet_status.empty() || capture.packet_status=="staged" ? capture.status : capture.packet_status.c_str();
        if (capture.conditional_pair) {
            out<<",\"conditionalPacket\":{\"schema\":\"frozen-draw-inputs-diagnostic-v1\",\"sceneIndependence\":\"unverified\",\"inputsFrozen\":"
               <<!capture.packet_file.empty()<<",\"packetBudgetBytes\":"<<conditional_input::byte_limit
               <<",\"packetReadbackBytesPerPoll\":"<<dp::packet_readbacks::raw_poll_bytes<<",\"readbackPolls\":"<<capture.conditional_read_polls
               <<",\"maxReadbackPollUs\":"<<capture.conditional_max_read_us<<",\"drawStageUs\":"<<capture.conditional_stage_us<<",\"inventory\":";
            const conditional_input::inventory empty;
            conditional_input::write(out,capture.conditional_inventory ? *capture.conditional_inventory : empty);
            if (capture.stencil_diagnostic) {
                out<<",\"stencilDiagnostic\":true,\"mergeable\":false";
                if (capture.stencil_state && capture.pipeline) {
                    out<<",\"stencilStateId\":"<<capture.stencil_state_id<<",\"stencilState\":";
                    dp::write_stencil_state(out,*capture.stencil_state,capture.stencil_reference,capture.pipeline->depth_stencil_view_flags);
                }
                out<<",\"stencilPreflight\":{\"complete\":"<<capture.stencil_preflight_complete
                   <<",\"postBytes\":"<<capture.stencil_post_size<<",\"inputCopiesQueued\":"<<capture.stencil_input_copies;
                if (capture.stencil_preflight_complete)
                    out<<",\"plannedStagingBytes\":"<<capture.stencil_planned_staging
                       <<",\"plannedPacketUpperBytes\":"<<capture.stencil_planned_packet;
                out<<'}';
                if (!capture.stencil_post_file.empty())
                    out<<",\"postDepthStencilFile\":"<<std::quoted(capture.stencil_post_file)<<",\"postDepthStencilSha256\":"<<std::quoted(capture.stencil_post_sha);
            }
            out<<",\"status\":"<<std::quoted(capture.packet_file.empty() ? (status ? status : "unavailable") :
                capture.stencil_diagnostic ? "captured_frozen_stencil_inputs" : "captured_frozen_inputs");
        } else out << ",\"drawPacket\":{\"status\":" << std::quoted(status);
        if (!capture.packet_file.empty()) out << ",\"file\":" << std::quoted(capture.packet_file);
        if (capture.private_pair) {
            if (!capture.conditional_pair) out << ",\"inputPolicy\":\"reflected-bound-immutable-textures-v1\"";
            out << ",\"textureInputs\":[";
            bool first = true;
            for (const auto &input : capture.private_textures) {
                if (!first) out << ',';
                first = false;
                const auto &d = input.desc;
                out << "{\"stage\":" << std::quoted(input.vertex ? "vs" : "ps") << ",\"slot\":" << input.slot
                    << ",\"usage\":" << d.Usage << ",\"bindFlags\":" << d.BindFlags
                    << ",\"cpuAccessFlags\":" << d.CPUAccessFlags << ",\"miscFlags\":" << d.MiscFlags
                    << ",\"format\":" << d.Format << ",\"width\":" << d.Width << ",\"height\":" << d.Height
                    << ",\"mipLevels\":" << d.MipLevels << ",\"arraySize\":" << d.ArraySize
                    << ",\"sampleCount\":" << d.SampleDesc.Count << ",\"viewFormat\":" << input.view_format << '}';
            }
            out << ']';
            if (!capture.packet_file.empty()) out << ",\"sha256\":" << std::quoted(capture.packet_sha256);
            if (!capture.packet_file.empty() || (capture.conditional_pair && !capture.before_sha256.empty() && !capture.after_sha256.empty()))
                out << ",\"beforeSha256\":" << std::quoted(capture.before_sha256)
                    << ",\"afterSha256\":" << std::quoted(capture.after_sha256);
        }
        if (!capture.packet_inputs.empty()) out << ",\"inputs\":" << capture.packet_inputs;
        out << '}';
    }
    if (capture.multi_pair && !capture.before_sha256.empty() && !capture.after_sha256.empty())
        out << ",\"beforeSha256\":" << std::quoted(capture.before_sha256) << ",\"afterSha256\":" << std::quoted(capture.after_sha256);
    if (!capture.before_file.empty()) out << ",\"beforeFile\":" << std::quoted(capture.before_file);
    if (!capture.after_file.empty()) out << ",\"afterFile\":" << std::quoted(capture.after_file);
    out << '}';
}

void write_terminal(std::ostringstream &out, const pixel_report &capture) {
    out << ",\"terminalColor\":{";
    write_surface_fields(out, capture);
    out << ",\"stage\":\"swapchain_before_reshade_and_dxgi_present\",\"formatSource\":\"swapchain_resource_desc\""
        << ",\"backBufferIndex\":" << capture.back_buffer_index;
    if (!capture.before_file.empty()) out << ",\"file\":" << std::quoted(capture.before_file);
    out << '}';
}

bool announce_ready() {
    const auto volume = std::filesystem::path(report_path).root_path().wstring();
    if (GetDriveTypeW(volume.c_str()) != DRIVE_FIXED || GetFileAttributesW(report_path.c_str()) != INVALID_FILE_ATTRIBUTES)
        return false;
    UCHAR bytes[16]{};
    if (BCryptGenRandom(nullptr, bytes, sizeof(bytes), BCRYPT_USE_SYSTEM_PREFERRED_RNG) < 0) return false;
    std::ostringstream token;
    token << std::hex << std::setfill('0');
    for (auto b : bytes) token << std::setw(2) << unsigned(b);
    request_token = token.str();
    std::ostringstream notice;
    notice << "{\"hostExecutable\":" << std::quoted(host_name()) << ",\"processId\":" << GetCurrentProcessId()
           << ",\"configurationSource\":" << std::quoted(configuration_source);
    if (pixel_capture_enabled) notice << ",\"drawIdentitySupported\":true,\"drawPairSupported\":true,\"drawKeySupported\":true,\"drawPairMaxOrdinal\":" << max_rows;
    if (generic_packets_enabled) notice << ",\"drawPairPacketSupported\":true";
    if (generic_packets_enabled && pixel_capture_enabled) notice << ",\"conditionalDrawPacketSupported\":true,\"conditionalStencilDiagnosticSupported\":true,\"conditionalDrawPacketMaxBytes\":"<<conditional_input::byte_limit;
    if (generic_packets_enabled && pixel_capture_enabled && !profile_report_base.empty())
        notice << ",\"drawMultiBurstSupported\":true,\"drawMultiBurstFrames\":4,\"drawMultiBurstMaxKeys\":3"
                  ",\"drawMultiBurstMaxPairs\":4,\"drawMultiBurstPacketBytesPerFrame\":8388608"
                  ",\"drawMultiBurstPayloadBytes\":83886080,\"drawMultiBurstReadbacksPerPresent\":1";
    if (pixel_capture_enabled && (fan_enabled || whole_tower))
        notice << ",\"genericOperationSupported\":true,\"genericOperationMaxKeys\":" << max_generic_keys
               << ",\"genericOperationMaxFrames\":" << fan_sequence_max_frames;
    if (fan_enabled || whole_tower)
        notice << ",\"referenceSupported\":true,\"referenceModes\":[\"selected_interval\",\"stage_rule_c_experimental\"]"
               << ",\"referenceSampling\":[\"head_then_doubling\",\"continuous\"]"
               << ",\"referenceQueueBytes\":" << reference_queue_bytes
               << ",\"stageQueueBytes\":" << std::min(stage_queue_bytes, reference_queue_bytes / 4)
               << ",\"referenceHeadFrames\":" << reference_head_frames
               << ",\"testFaultsAllowed\":" << (reference_test.allowed ? "true" : "false")
               << ",\"testFaultsActive\":" << (reference_test.any() ? "true" : "false")
               << ",\"testFaultsIgnored\":" << (reference_test.ignored ? "true" : "false")
               << ",\"labReferenceDiskReserveGiB\":" << (reference_disk_extra_reserve >> 30);
    if (pixel_capture_enabled) notice << ",\"drawMultiKeySupported\":true,\"drawMultiKeyMaxKeys\":" << max_multi_keys
        << ",\"drawMultiKeyMaxPairs\":" << max_multi_pairs;
    if (draw_packet_enabled) notice << ",\"requestedPacketLayer\":" << std::quoted(packet_layer());
    if (fan_enabled) notice << ",\"fanCastSupported\":true,\"fanCastTimeoutMs\":" << fan_timeout_ms
                            << ",\"fanSequenceSupported\":true,\"fanSequenceRequestTokenBound\":true,\"fanSequenceMaxFrames\":" << fan_sequence_max_frames
                            << ",\"fanSequenceAlphaWitnessSupported\":" << (fan_packet_enabled ? "true" : "false")
                            << ",\"fanSequenceFullTargetSupported\":" << (fan_packet_enabled ? "true" : "false")
                            << ",\"fanSequenceFastFullTargetSupported\":true"
                            << ",\"fanSequencePaced60Supported\":true"
                            << ",\"fanAutoStartSupported\":true,\"fanManualStopSupported\":true"
                            << ",\"fanLightPacketsSupported\":" << (fan_packet_enabled ? "true" : "false")
                            << ",\"fanCoveragePacketSupported\":" << (fan_packet_enabled ? "true" : "false");
    if (whole_tower && manual) notice << ",\"towerAutoStartSupported\":true,\"towerManualStopSupported\":true,\"towerGroundPaced60Supported\":true,\"towerGroundPaced60MaxFrames\":"
                                     << tower_ground::max_frames;
    if (fan_enabled || whole_tower) notice << ",\"autoStartTimeoutMs\":" << operation_trigger::timeout_ms;
    if (!profile_report_base.empty()) notice << ",\"sessionShot\":" << session_shot;
    notice << ",\"token\":" << std::quoted(request_token) << "}\n";
    changes = FindFirstChangeNotificationW(std::filesystem::path(report_path).parent_path().c_str(), FALSE,
                                            FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE | FILE_NOTIFY_CHANGE_SIZE);
    return publish_new(report_path + L".ready.json", notice.str());
}

void stop_request_watch() {
    if (changes != INVALID_HANDLE_VALUE) {
        FindCloseChangeNotification(changes);
        changes = INVALID_HANDLE_VALUE;
    }
}

void advance_profile_shot() {
    stop_request_watch();
    idle_present_qpc = {};
    ++session_shot;
    report_path = profile_report_base + L"-shot-" + std::to_wstring(session_shot) + L".json";
    request_path = report_path + L".arm";
    request_token.clear();
}

enum class arm_request { none, tower, draw_identity, draw_pair, draw_pair_packet, draw_key, draw_key_packet, conditional_key, conditional_ordinal, stencil_key, stencil_ordinal, draw_burst, fan, fan_coverage_packet, fan_light_packets, fan_sequence, fan_sequence_full,
                         fan_sequence_fast, fan_sequence_paced60, tower_ground_paced60, fan_auto60, tower_auto60,
                         fan_manual60, tower_manual60, generic_manual60, stop_save, cancel_fan };

arm_request read_request(unsigned *pair_ordinal = nullptr, uint64_t *draw_key = nullptr, multi_request *multi = nullptr) {
    if (changes != INVALID_HANDLE_VALUE) {
        // Avoid per-frame file I/O while the user is still entering the studio.
        if (WaitForSingleObject(changes, 0) == WAIT_TIMEOUT) return arm_request::none;
        if (!FindNextChangeNotification(changes)) stop_request_watch();
    }
    HANDLE file = CreateFileW(request_path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                              nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return arm_request::none;
    char buffer[4096]{};   // max_generic_keys of 17 characters each, and the rest of the command
    static_assert(sizeof(buffer) > max_generic_keys * 17 + 512);
    DWORD n = 0;
    bool read = ReadFile(file, buffer, sizeof(buffer), &n, nullptr);
    CloseHandle(file);
    if (!read || n == sizeof(buffer)) return arm_request::none;
    while (n && (buffer[n-1] == '\r' || buffer[n-1] == '\n')) --n;
    const std::string_view command(buffer, n);
    if (command.substr(0, request_token.size()) != request_token) return arm_request::none;
    auto suffix = command.substr(request_token.size());
    if (suffix.empty()) return arm_request::tower;
    // 0.8.0-dev: TOKEN:<manual mode>:...:ref asks for the same-frame reference.
    bool wants_reference = false, wants_stage = false, wants_continuous = false;
    for (const std::string_view manual_mode : {std::string_view(":generic-manual60:"), std::string_view(":fan-manual60:"),
                                               std::string_view(":tower-manual60:")}) {
        if (suffix.substr(0, manual_mode.size()) != manual_mode) continue;
        for (const std::string_view reference_suffix : {std::string_view(":ref-stage-burst"), std::string_view(":ref-burst"),
                                                        std::string_view(":ref-stage"), std::string_view(":ref")}) {
            if (suffix.size() > manual_mode.size() + reference_suffix.size() &&
                suffix.substr(suffix.size() - reference_suffix.size()) == reference_suffix) {
                suffix.remove_suffix(reference_suffix.size());
                wants_reference = true;
                wants_stage = reference_suffix.find("stage") != std::string_view::npos;
                wants_continuous = reference_suffix.find("burst") != std::string_view::npos;
                break;
            }
        }
    }
    if (pixel_capture_enabled && suffix == ":draw-identity") return arm_request::draw_identity;
    constexpr std::string_view multi_packet_prefix = ":draw-keys-packet:";
    const bool multi_packet = generic_packets_enabled && suffix.substr(0,multi_packet_prefix.size()) == multi_packet_prefix;
    constexpr std::string_view burst_prefix = ":draw-keys-burst-packet:";
    const bool is_burst = generic_packets_enabled && !profile_report_base.empty() && suffix.substr(0,burst_prefix.size()) == burst_prefix;
    const std::string_view multi_prefix = is_burst ? burst_prefix : multi_packet ? multi_packet_prefix : ":draw-keys:";
    if (multi && pixel_capture_enabled && suffix.substr(0,multi_prefix.size()) == multi_prefix) {
        auto tail = suffix.substr(multi_prefix.size());
        multi_request parsed;
        for (;;) {
            const auto comma = tail.find(',');
            const auto word = tail.substr(0,comma);
            if (parsed.count == max_multi_keys || word.size() != 16 || word.find_first_not_of("0123456789abcdef") != word.npos)
                return arm_request::none;
            uint64_t key = 0;
            const auto number = std::from_chars(word.data(),word.data()+word.size(),key,16);
            if (number.ec != std::errc{} || !key || parsed.contains(key)) return arm_request::none;
            parsed.keys[parsed.count++] = key;
            if (comma == tail.npos) break;
            tail.remove_prefix(comma+1);
        }
        if (parsed.count < 2) return arm_request::none;
        *multi = parsed;
        if (is_burst) return arm_request::draw_burst;
        return multi_packet ? arm_request::draw_key_packet : arm_request::draw_key;
    }
    constexpr std::string_view key_packet_prefix = ":draw-key-packet:";
    const bool key_packet = generic_packets_enabled && suffix.substr(0, key_packet_prefix.size()) == key_packet_prefix;
    constexpr std::string_view cond_key_prefix=":draw-key-conditional:";
    constexpr std::string_view stencil_key_prefix=":draw-key-stencil:";
    const bool stencil_key=generic_packets_enabled && suffix.substr(0,stencil_key_prefix.size())==stencil_key_prefix;
    const bool conditional_key=generic_packets_enabled && suffix.substr(0,cond_key_prefix.size())==cond_key_prefix;
    const std::string_view key_prefix = stencil_key ? stencil_key_prefix : conditional_key ? cond_key_prefix : key_packet ? key_packet_prefix : ":draw-key:";
    if (draw_key && pixel_capture_enabled && suffix.substr(0, key_prefix.size()) == key_prefix) {
        const auto text = suffix.substr(key_prefix.size());
        if (text.size() != 16 || text.find_first_not_of("0123456789abcdef") != text.npos) return arm_request::none;
        uint64_t key = 0;
        const auto result = std::from_chars(text.data(), text.data() + text.size(), key, 16);
        if (result.ec != std::errc{} || !key) return arm_request::none;
        *draw_key = key;
        return stencil_key ? arm_request::stencil_key : conditional_key ? arm_request::conditional_key : key_packet ? arm_request::draw_key_packet : arm_request::draw_key;
    }
    constexpr std::string_view packet_prefix = ":draw-pair-packet:";
    const bool wants_packet = generic_packets_enabled && suffix.substr(0, packet_prefix.size()) == packet_prefix;
    constexpr std::string_view cond_pair_prefix=":draw-pair-conditional:";
    constexpr std::string_view stencil_pair_prefix=":draw-pair-stencil:";
    const bool stencil_pair=generic_packets_enabled && suffix.substr(0,stencil_pair_prefix.size())==stencil_pair_prefix;
    const bool conditional_pair=generic_packets_enabled && suffix.substr(0,cond_pair_prefix.size())==cond_pair_prefix;
    const std::string_view pair_prefix = stencil_pair ? stencil_pair_prefix : conditional_pair ? cond_pair_prefix : wants_packet ? packet_prefix : ":draw-pair:";
    if (pair_ordinal && pixel_capture_enabled && suffix.substr(0, pair_prefix.size()) == pair_prefix) {
        const auto number = suffix.substr(pair_prefix.size());
        unsigned ordinal = 0;
        const auto result = std::from_chars(number.data(), number.data() + number.size(), ordinal);
        if (result.ec == std::errc{} && result.ptr == number.data() + number.size() && ordinal && ordinal <= max_rows) {
            *pair_ordinal = ordinal;
            return stencil_pair ? arm_request::stencil_ordinal : conditional_pair ? arm_request::conditional_ordinal : wants_packet ? arm_request::draw_pair_packet : arm_request::draw_pair;
        }
        return arm_request::none;
    }
    // TOKEN:generic-manual60:FRAMES:KEY[,KEY...] with 1..max_generic_keys distinct keys.
    constexpr std::string_view generic_prefix = ":generic-manual60:";
    if (pixel_capture_enabled && (fan_enabled || whole_tower) && suffix.substr(0, generic_prefix.size()) == generic_prefix) {
        auto tail = suffix.substr(generic_prefix.size());
        const auto colon = tail.find(':');
        if (colon == tail.npos) return arm_request::none;
        unsigned frames = 0;
        const auto number = tail.substr(0, colon);
        const auto counted = std::from_chars(number.data(), number.data() + number.size(), frames);
        if (counted.ec != std::errc{} || counted.ptr != number.data() + number.size() ||
            frames < 2 || frames > fan_sequence_max_frames) return arm_request::none;
        tail.remove_prefix(colon + 1);
        std::array<uint64_t, max_generic_keys> keys{};
        unsigned count = 0;
        std::string json = "[";
        for (;;) {
            const auto comma = tail.find(',');
            const auto word = tail.substr(0, comma);
            if (count == max_generic_keys || word.size() != 16 || word.find_first_not_of("0123456789abcdef") != word.npos)
                return arm_request::none;
            uint64_t key = 0;
            const auto parsed = std::from_chars(word.data(), word.data() + word.size(), key, 16);
            if (parsed.ec != std::errc{} || !key ||
                std::find(keys.begin(), keys.begin() + count, key) != keys.begin() + count) return arm_request::none;
            if (count) json += ',';
            json += '"';
            json.append(word);
            json += '"';
            keys[count++] = key;
            if (comma == tail.npos) break;
            tail.remove_prefix(comma + 1);
        }
        json += ']';
        requested_sequence_frames = frames;
        generic_selectors = keys;
        generic_selector_count = count;
        requested_generic_keys = std::move(json);
        requested_reference = wants_reference;
        requested_stage = wants_stage;
        requested_continuous = wants_continuous;
        return arm_request::generic_manual60;
    }
    if (fan_enabled && suffix == ":fan") return arm_request::fan;
    if (fan_packet_enabled && suffix == ":fan-coverage-packet") return arm_request::fan_coverage_packet;
    if (fan_packet_enabled && suffix == ":fan-light-packets") return arm_request::fan_light_packets;
    constexpr std::string_view sequence_prefix = ":fan-sequence:";
    constexpr std::string_view full_prefix = ":fan-sequence-full:";
    constexpr std::string_view fast_prefix = ":fan-sequence-fast:";
    constexpr std::string_view paced_prefix = ":fan-sequence-paced60:";
    constexpr std::string_view tower_prefix = ":tower-ground-paced60:";
    constexpr std::string_view fan_auto_prefix = ":fan-auto60:";
    constexpr std::string_view tower_auto_prefix = ":tower-auto60:";
    constexpr std::string_view fan_manual_prefix = ":fan-manual60:";
    constexpr std::string_view tower_manual_prefix = ":tower-manual60:";
    const bool fan_manual = fan_enabled && suffix.substr(0, fan_manual_prefix.size()) == fan_manual_prefix;
    const bool tower_manual = whole_tower && suffix.substr(0, tower_manual_prefix.size()) == tower_manual_prefix;
    const bool fan_auto = fan_enabled && suffix.substr(0, fan_auto_prefix.size()) == fan_auto_prefix;
    const bool tower_auto = whole_tower && suffix.substr(0, tower_auto_prefix.size()) == tower_auto_prefix;
    const bool full_sequence = suffix.substr(0, full_prefix.size()) == full_prefix;
    const bool fast_sequence = suffix.substr(0, fast_prefix.size()) == fast_prefix;
    const bool paced_sequence = suffix.substr(0, paced_prefix.size()) == paced_prefix;
    const bool tower_sequence = whole_tower && suffix.substr(0, tower_prefix.size()) == tower_prefix;
    if ((fan_packet_enabled && full_sequence) ||
        (fan_enabled && (fast_sequence || paced_sequence || suffix.substr(0, sequence_prefix.size()) == sequence_prefix)) ||
        tower_sequence || fan_auto || tower_auto || fan_manual || tower_manual) {
        const auto prefix_size = tower_manual ? tower_manual_prefix.size() : fan_manual ? fan_manual_prefix.size() :
                                 tower_auto ? tower_auto_prefix.size() : fan_auto ? fan_auto_prefix.size() :
                                 tower_sequence ? tower_prefix.size() : paced_sequence ? paced_prefix.size() : fast_sequence ? fast_prefix.size() :
                                 full_sequence ? full_prefix.size() : sequence_prefix.size();
        const auto number = suffix.substr(prefix_size);
        unsigned frames = 0;
        const auto result = std::from_chars(number.data(), number.data() + number.size(), frames);
        if (result.ec == std::errc{} && result.ptr == number.data() + number.size() &&
            frames >= (fan_auto ? 3u : 2u) && frames <= (tower_sequence || tower_auto || tower_manual ? tower_ground::max_frames : fan_sequence_max_frames)) {
            requested_sequence_frames = frames;
            requested_reference = wants_reference && (fan_manual || tower_manual);
            requested_stage = wants_stage && requested_reference;
            requested_continuous = wants_continuous && requested_reference;
            if (fan_manual) return arm_request::fan_manual60;
            if (tower_manual) return arm_request::tower_manual60;
            if (fan_auto) return arm_request::fan_auto60;
            if (tower_auto) return arm_request::tower_auto60;
            if (tower_sequence) return arm_request::tower_ground_paced60;
            if (paced_sequence) return arm_request::fan_sequence_paced60;
            return fast_sequence ? arm_request::fan_sequence_fast : (full_sequence ? arm_request::fan_sequence_full : arm_request::fan_sequence);
        }
    }
    if ((fan_enabled || whole_tower) && suffix == ":cancel") return arm_request::cancel_fan;
    if ((fan_enabled || whole_tower) && suffix == ":stop-save") return arm_request::stop_save;
    return arm_request::none;
}

bool inventory_blend_consistent(const D3D11_RENDER_TARGET_BLEND_DESC &blend, tower_inventory::mode mode) {
    switch (mode) {
    case tower_inventory::mode::screen: return rgb_blend_consistent(blend, true);
    case tower_inventory::mode::add: return rgb_blend_consistent(blend, false);
    case tower_inventory::mode::blend: return alpha_over(blend);
    }
    return false;
}

void write_inventory(std::ostringstream &out, const draw &row, unsigned used) {
    const bool exact = exact_texture_set(used);
    out << ",\"towerInventory\":{\"classification\":\"" << (exact ? "exact_texture_set" : "partial_or_shared") << '"';
    const auto write_definitions = [&](bool matching_blend) {
        bool first = true;
        for (const auto &particle : tower_inventory::particles) {
            const bool matches = exact ? particle.texture_mask == used : (particle.texture_mask & used) != 0;
            if (!matches || (matching_blend && !inventory_blend_consistent(row.blend, particle.draw_mode))) continue;
            if (!first) out << ',';
            first = false;
            out << particle.definition;
        }
    };
    out << ",\"authoredDefinitions\":[";
    write_definitions(false);
    out << "],\"blendConsistentDefinitions\":[";
    write_definitions(true);
    out << "]}";
}

void write_packet_selection(std::ostringstream &out) {
    const auto sampled = std::find_if(pixel_captures.begin(), pixel_captures.end(),
                                      [](const auto &p) { return p.packet_selected; });
    const auto textures_matched = std::count_if(rows.begin(), rows.end(), has_packet_textures);
    const auto eligible = std::count_if(rows.begin(), rows.end(), matches_packet_layer);
    const char *status = "no_matching_draw_in_recorded_rows";
    if (sampled != pixel_captures.end()) {
        status = sampled->packet_file.empty() ? "selected_without_packet" : "captured";
    } else if (eligible) {
        status = "eligible_draw_outside_capture_budget";
    } else if (textures_matched) {
        status = "texture_match_without_required_draw_state";
    }
    out << ",\"drawPacketMode\":\"alternating_single_draw\",\"drawPacketSelection\":{\"requestedLayer\":"
        << std::quoted(packet_layer()) << ",\"status\":" << std::quoted(status)
        << ",\"matchedTextureDraws\":" << textures_matched << ",\"eligibleDraws\":" << eligible;
    if (sampled != pixel_captures.end()) out << ",\"sequence\":" << sampled->sequence;
    out << '}';
}

void write_packet_metadata(std::ostringstream &out) {
    const auto stats = dp::read_metadata_stats();
    constexpr std::array names{"inputLayout", "vertexShader", "pixelShader"};
    out << ",\"drawPacketMetadata\":{\"inputLayoutBudgetBytes\":" << dp::layout_budget
        << ",\"shaderBudgetBytes\":" << dp::shader_budget;
    if (dp::shader_cache_enabled) {
        out << ",\"shaderCache\":{\"fileOpened\":" << (dp::shader_cache_file.load() != INVALID_HANDLE_VALUE)
            << ",\"vertexBudgetBytes\":" << dp::shader_cache_budgets[0]
            << ",\"pixelBudgetBytes\":" << dp::shader_cache_budgets[1]
            << ",\"vertexEntryLimit\":" << dp::shader_cache_entry_limits[0]
            << ",\"pixelEntryLimit\":" << dp::shader_cache_entry_limits[1]
            << ",\"freeSpaceReserveBytes\":" << dp::shader_cache_free_reserve << '}';
    }
    for (size_t i = 0; i < stats.size(); ++i) {
        const auto &part = stats[i];
        out << ',' << std::quoted(names[i]) << ":{\"creationEvents\":" << part.creation_events
            << ",\"liveBytes\":" << part.live_bytes << ",\"budgetRejected\":" << part.budget_exceeded
            << ",\"unsupportedDescriptions\":" << part.unsupported_description
            << ",\"privateDataWriteFailures\":" << part.write_failed;
        if (dp::shader_cache_enabled && i != 0) {
            out << ",\"cacheBytes\":" << part.cache_bytes
                << ",\"cacheEntries\":" << part.cache_entries << ",\"cacheHits\":" << part.cache_hits
                << ",\"cacheUnavailable\":" << part.cache_unavailable << ",\"cacheLowSpaceRejected\":" << part.cache_low_space
                << ",\"cacheWriteFailures\":" << part.cache_write_failed << ",\"cacheHashFailures\":" << part.cache_hash_failed
                << ",\"cacheReadFailures\":" << part.cache_read_failed;
        }
        out << '}';
    }
    out << '}';
}

void write_fan_coverage_packet(std::ostringstream &out) {
    const char *status = "no_qualifying_coverage";
    if (fan_packet_attempt_sequence) {
        status = "unmatched_frame";
        if (sampled_present == fan_packet_attempt_present) {
            const auto candidate = std::find_if(pixel_captures.begin(), pixel_captures.end(), [](const auto &capture) {
                return capture.packet_selected && capture.sequence == fan_packet_attempt_sequence;
            });
            status = candidate != pixel_captures.end() && !candidate->packet_file.empty() ? "captured" : "unavailable";
        }
    }
    out << ",\"coveragePacket\":{\"status\":" << std::quoted(status);
    if (fan_packet_attempt_sequence) out << ",\"attemptedPresent\":" << fan_packet_attempt_present
                                         << ",\"attemptedSequence\":" << fan_packet_attempt_sequence;
    if (!fan_packet_attempt_detail.empty()) out << ",\"attemptStatus\":" << std::quoted(fan_packet_attempt_detail);
    out << '}';
}

void write_fan_light_packets(std::ostringstream &out) {
    out << ",\"lightPackets\":{\"maxPackets\":2";
    for (size_t i = 0; i < fan_light_packet_sequences.size(); ++i) {
        const auto sequence = fan_light_packet_sequences[i];
        const auto capture = std::find_if(pixel_captures.begin(), pixel_captures.end(), [&](const auto &p) {
            return p.packet_selected && p.sequence == sequence;
        });
        const bool saved = capture != pixel_captures.end() && !capture->packet_file.empty();
        out << (i == 0 ? ",\"screen\":{" : ",\"add\":{")
            << "\"status\":" << std::quoted(saved ? "captured" : sequence ? "unavailable" : "not_seen");
        if (sequence) out << ",\"sequence\":" << sequence;
        if (saved) out << ",\"file\":" << std::quoted(capture->packet_file);
        if (sequence && !saved) {
            const char *detail = "capture_not_retained";
            if (capture != pixel_captures.end())
                detail = capture->packet_status.empty() || capture->packet_status == "staged" ?
                         capture->status : capture->packet_status.c_str();
            out << ",\"detail\":" << std::quoted(detail);
        }
        out << '}';
    }
    out << '}';
}

template<class Captures>
void write_events(std::ostringstream &out, const std::vector<draw> &records,
                  const Captures &captures, bool fan_mode,
                  const std::vector<draw_identity::row> *identities = nullptr, bool pair_mode = false,
                  bool tower_inventory_enabled = false) {
    out << ",\"events\":[\n";
    for (size_t n = 0; n < records.size(); ++n) {
        const auto &r = records[n];
        const auto &args = r.args;
        const auto &b = r.blend;
        const auto sequence = (fan_mode || pair_mode) ? r.draw_ordinal : n + 1;
        std::bitset<std::size(fingerprints)> used;
        if (n) out << ",\n";
        out << "{\"sequence\":" << sequence << ",\"type\":\"" << (args.indexed ? "draw_indexed" : "draw")
            << "\",\"elementCount\":" << args.count << ",\"instances\":" << args.instances
            << ",\"firstElement\":" << args.first_element << ",\"baseVertex\":" << args.base_vertex
            << ",\"firstInstance\":" << args.first_instance
            << ",\"drawThreadId\":" << r.thread_id
            << ",\"blendEnabled\":" << bool(b.BlendEnable) << ",\"srcBlend\":" << b.SrcBlend
            << ",\"dstBlend\":" << b.DestBlend << ",\"blendOp\":" << b.BlendOp
            << ",\"srcAlphaBlend\":" << b.SrcBlendAlpha << ",\"dstAlphaBlend\":" << b.DestBlendAlpha
            << ",\"alphaBlendOp\":" << b.BlendOpAlpha << ",\"writeMask\":" << unsigned(b.RenderTargetWriteMask)
            << ",\"boundPsViews\":" << r.bound_views << ",\"psSlotsReflected\":" << r.reflected;
        if (identities) {
            out << ",\"drawOrdinal\":" << r.draw_ordinal;
            if (r.key) out << ",\"drawKey\":" << std::quoted(draw_key_text(r.key));
            if (r.multi_key) out << ",\"multiDrawKey\":" << std::quoted(draw_key_text(r.multi_key));
            if (r.generic_key) out << ",\"genericDrawKey\":" << std::quoted(draw_key_text(r.generic_key));
            draw_identity::write_row(out, (*identities)[n]);
        }
        if (fan_mode) {
            out << ",\"fanTextures\":[";
            for (size_t j = 0; j < r.matches.size(); ++j) {
                const auto &m = r.matches[j];
                if (j) out << ',';
                out << "{\"slot\":" << m.slot << ",\"name\":" << std::quoted(fan_inventory::fingerprints[m.texture].name) << '}';
            }
            out << ']';
            for (const auto &capture : captures) {
                if (capture.sequence != sequence || !capture.status) continue;
                const auto used_fan = texture_mask(r);
                const unsigned anchor = (used_fan & (1u << fan_coverage_texture)) ? fan_coverage_texture :
                    ((used_fan & (1u << fan_lightning_texture)) ? fan_lightning_texture : fan_add_texture);
                out << ",\"fanCandidate\":{\"role\":" << std::quoted(capture.rule)
                    << ",\"expectedBlendAndTarget\":" << capture.fan_expected_state << ",\"authoredParticleDefinitions\":[";
                bool comma = false;
                for (const auto &particle : fan_inventory::particles) {
                    if (particle.texture_mask != (1u << anchor)) continue;
                    if (comma) out << ',';
                    out << particle.definition;
                    comma = true;
                }
                out << "]}";
                write_pixel_capture(out, capture, true);
                break;
            }
            out << '}';
            continue;
        }
        out << ",\"towerTextures\":[";
        for (size_t j = 0; j < r.matches.size(); ++j) {
            const auto &m = r.matches[j];
            if (j) out << ',';
            out << "{\"slot\":" << m.slot << ",\"name\":\"" << fingerprints[m.texture].name << "\"}";
            used.set(m.texture);
        }
        out << "],\"towerCandidates\":[";
        const bool body = used.test(0) && used.test(1) && used.test(2);
        if (body) {
            out << "{\"authoredParticle\":2,\"expectedMode\":\"screen\",\"rgbBlendConsistent\":"
                << rgb_blend_consistent(b, true) << "}";
        }
        if (used.test(1) && used.test(3)) {
            if (body) out << ',';
            out << "{\"authoredParticle\":3,\"expectedMode\":\"add\",\"rgbBlendConsistent\":"
                << rgb_blend_consistent(b, false) << "}";
        }
        out << ']';
        if (tower_inventory_enabled && used.any()) write_inventory(out, r, static_cast<unsigned>(used.to_ulong()));
        for (const auto &capture : captures) {
            if (capture.sequence == sequence && capture.status) write_pixel_capture(out, capture, tower_inventory_enabled || pair_mode);
        }
        out << '}';
    }
    out << "\n]}\n";
}

void write_fan_observations(std::ostringstream &out) {
    out << ",\"observations\":[";
    for (size_t i = 0; i < fan_observations.size(); ++i) {
        const auto &entry = fan_observations[i];
        const auto &b = entry.blend;
        if (i) out << ',';
        out << "{\"texture\":" << std::quoted(fan_inventory::fingerprints[entry.texture].name)
            << ",\"slot\":" << entry.slot << ",\"count\":" << entry.count << ",\"viewFormat\":" << entry.view_format
            << ",\"blendEnabled\":" << bool(b.BlendEnable) << ",\"srcBlend\":" << b.SrcBlend << ",\"dstBlend\":" << b.DestBlend
            << ",\"blendOp\":" << b.BlendOp << ",\"writeMask\":" << unsigned(b.RenderTargetWriteMask) << '}';
    }
    out << ']';
}

void write_draw_pair(std::ostringstream &out, const pixel_report &pair, const pixel_report &terminal) {
    const auto selected = requested_draw_key ? matched_key_ordinal : requested_pair_ordinal;
    const auto event = std::find_if(rows.begin(), rows.end(), [&](const auto &row) {
        return row.draw_ordinal == selected;
    });
    const bool observed = event != rows.end();
    const auto *identity = observed ? &identity_rows[event - rows.begin()] : nullptr;
    const bool order_complete = sampled_present && !key_order_uncertain &&
        !deferred && !identity_indirect_draws && !identity_deferred_submissions &&
        rows.size() == size_t(draw_count) + indexed_count &&
        std::is_sorted(rows.begin(), rows.end(), [](const auto &left, const auto &right) {
            return left.draw_ordinal < right.draw_ordinal;
        });
    const bool all_keys_known = !requested_draw_key || std::none_of(identity_rows.begin(), identity_rows.end(),
        [](const auto &row) { return row.incomplete_reason != nullptr; });
    const bool selection_complete = identity && !identity->incomplete_reason && order_complete && all_keys_known;
    const bool rt0_matches_event = identity && pair.identity_resource_id && pair.identity_view_id &&
        std::any_of(identity->render_targets.begin(), identity->render_targets.end(), [&](const auto &target) {
            return target.slot == 0 && target.resource_id == pair.identity_resource_id &&
                target.view_id == pair.identity_view_id && target.first_mip == 0 && target.first_slice == 0;
        });
    const bool same_terminal_resource = pair.identity_resource_id && pair.identity_resource_id == terminal.identity_resource_id;
    const bool same_terminal_crop = same_terminal_resource && pair.width && pair.height &&
        pair.x == terminal.x && pair.y == terminal.y && pair.width == terminal.width && pair.height == terminal.height;
    const bool captured = pair.status && std::strcmp(pair.status, "captured") == 0;
    const char *status = pair.status ? pair.status :
        !sampled_present ? "swapchain_destroyed" : !requested_draw_key ? "ordinal_not_observed" :
        order_complete && all_keys_known ? "key_not_observed" : "key_search_incomplete";
    out << ",\"drawPair\":{";
    if (requested_pair_packet) out << "\"packetRequested\":true,";
    if (requested_conditional) out << "\"conditionalPacketRequested\":true,";
    if (requested_stencil_diagnostic) out << "\"stencilDiagnosticRequested\":true,";
    if (requested_draw_key) {
        const auto count = std::count_if(rows.begin(), rows.end(), [](const auto &r) { return (requested_conditional ? r.multi_key : r.key) == requested_draw_key; });
        out << "\"requestedKey\":" << std::quoted(draw_key_text(requested_draw_key)) << ",\"keyMatchCount\":" << count
            << ",\"requestedOrdinal\":null,\"matchedOrdinal\":";
        if (matched_key_ordinal) out << matched_key_ordinal;
        else out << "null";
    } else out << "\"requestedOrdinal\":" << requested_pair_ordinal;
    out << ",\"status\":" << std::quoted(status) << ",\"directDrawOrdinalCaptured\":";
    if (captured) out << pair.sequence;
    else out << "null";
    out << ",\"ordinalObserved\":" << observed << ",\"selectionComplete\":" << selection_complete
        << ",\"rt0MatchesEvent\":" << rt0_matches_event
        << ",\"sameTerminalResource\":" << same_terminal_resource << ",\"sameTerminalCrop\":" << same_terminal_crop
        << ",\"sameTerminalEncoding\":" << (same_terminal_crop && pair.view_format == terminal.view_format) << '}';
}

struct multi_selection {
    bool complete;
    multi_request request;
    unsigned matches;
    bool packets;
    std::array<uint64_t, max_multi_pairs> command_epochs;
};

multi_selection snapshot_multi_selection() {
    bool complete = sampled_present && !readback_cancelled && !key_order_uncertain && !deferred && !identity_indirect_draws &&
        !identity_deferred_submissions && identity_rows.size() == rows.size() &&
        rows.size() == size_t(draw_count)+indexed_count && !draw_identity::session_ids().session.empty();
    for (size_t i=0;i<rows.size() && complete;++i)
        complete = rows[i].draw_ordinal == i+1 && !identity_rows[i].incomplete_reason;
    return {complete, requested_multi, multi_matches, requested_pair_packet, multi_commands};
}

template<class Captures>
const char *write_multi_report(std::ostringstream &out, const multi_selection &selection, const std::vector<draw> &records,
                        const std::vector<draw_identity::row> &identities, const Captures &captures) {
    const bool complete=selection.complete;
    const auto &requested=selection.request;
    const auto matches=selection.matches;
    bool all_keys = true;
    for (unsigned i=0;i<requested.count;++i)
        all_keys &= std::any_of(records.begin(),records.end(),[&](const auto &r){return r.multi_key==requested.keys[i];});
    const unsigned retained = std::min(matches,max_multi_pairs);
    bool planes = retained > 0, same = true, adjacent = true, command_gap = false, bytes_chain = true;
    bool safe_outputs = true;
    bool packets = selection.packets && complete && all_keys && retained >= 2 && retained == matches;
    out << ",\"drawMulti\":{\"version\":1,\"requestedKeys\":[";
    for (unsigned i=0;i<requested.count;++i) {
        if (i) out << ',';
        out << std::quoted(draw_key_text(requested.keys[i]));
    }
    out << "],\"packetRequested\":" << selection.packets << ",\"matchCount\":" << matches
        << ",\"maxPairs\":" << max_multi_pairs << ",\"maxPacketBytesPerDraw\":8388608,\"selectedOrdinals\":[";
    const auto &first = captures[0];
    for (unsigned i=0;i<retained;++i) {
        const auto &cap = captures[i];
        if (i) out << ',';
        out << cap.sequence;
        const bool recorded = cap.sequence && cap.sequence<=records.size() && cap.sequence<=identities.size() &&
            cap.status && !std::strcmp(cap.status,"captured") &&
            cap.forwarded && cap.view_format==DXGI_FORMAT_R16G16B16A16_FLOAT && cap.samples==1 &&
            cap.identity_resource_id && cap.identity_view_id && cap.before_sha256.size()==64 && cap.after_sha256.size()==64;
        planes &= recorded;
        if (recorded) {
            const auto &id = identities[cap.sequence-1];
            same &= records[cap.sequence-1].draw_ordinal==cap.sequence && requested.contains(records[cap.sequence-1].multi_key) &&
                std::any_of(id.render_targets.begin(),id.render_targets.end(),[&](const auto &t){
                    return !t.slot && t.view_id==cap.identity_view_id && t.resource_id==cap.identity_resource_id &&
                        !t.first_mip && !t.first_slice;
                });
        }
        safe_outputs &= cap.pipeline && cap.pipeline->render_targets.to_ulong()==1 && cap.pipeline->stream_output.none() &&
            cap.pipeline->output_uavs.none() && !cap.pipeline->depth_may_write && !cap.pipeline->stencil_may_write && !cap.pipeline->predication;
        packets &= cap.packet_status=="captured" && !cap.packet_file.empty() && cap.packet_sha256.size()==64;
        if (i) {
            const auto &prev=captures[i-1];
            adjacent &= cap.sequence==prev.sequence+1;
            same &= first.identity_resource_id==cap.identity_resource_id && first.identity_view_id==cap.identity_view_id &&
                first.target_width==cap.target_width && first.target_height==cap.target_height &&
                first.x==cap.x && first.y==cap.y && first.width==cap.width && first.height==cap.height &&
                first.view_format==cap.view_format && first.resource_format==cap.resource_format;
            command_gap |= selection.command_epochs[i]!=selection.command_epochs[i-1];
            bytes_chain &= !prev.after_sha256.empty() && prev.after_sha256==cap.before_sha256;
        }
    }
    const char *status = !complete ? "frame_coverage_incomplete" : matches>max_multi_pairs ? "match_budget_exceeded" :
        !all_keys ? "requested_key_absent" : !planes ? "selected_pair_unavailable" : !same ? "rt0_mismatch" :
        !adjacent ? "intervening_direct_draw" : command_gap ? "intervening_resource_command" :
        !bytes_chain ? "rt0_plane_discontinuity" : !safe_outputs ? "unsafe_pipeline_outputs" :
        selection.packets && !packets ? "private_packet_unavailable" : "contiguous_evidence";
    out << "],\"status\":" << std::quoted(status) << ",\"completeDirectCoverage\":" << complete
        << ",\"allKeysObserved\":" << all_keys << ",\"observedCommandBetweenMatches\":" << command_gap
        << ",\"adjacentDirectOrdinals\":" << (retained>1&&adjacent) << ",\"sameRt0AndCrop\":" << (planes&&same)
        << ",\"afterBeforeHashChain\":" << (retained>1&&planes&&bytes_chain) << ",\"allPrivatePacketsCaptured\":" << packets
        << ",\"transferVerified\":false,\"scope\":\"observed_commands_and_fp16_crop_only\""
           ",\"unobserved\":[\"discard_resource_or_view\",\"unhooked_commands\",\"whole_changed_scene_holdout\"]}";
    return status;
}

void write_report_header(std::ostringstream &out, const api::resource_desc &back_buffer) {
    const auto &size = back_buffer.texture;
    out << std::boolalpha << "{\n\"api\":\"D3D11\",\"sdkApi\":" << RESHADE_API_VERSION
        << ",\"hostExecutable\":" << std::quoted(host_name())
        << ",\"captureMode\":\"" << (manual ? "manual" : "present_number") << "\""
        << ",\"configurationSource\":" << std::quoted(configuration_source)
        << ",\"pixelCaptureMode\":" << std::quoted(requested_multi.count ? "draw_multi_key_rt0" : is_pair_request() ? "draw_pair_rt0" :
            identity_cache ? "draw_identity_terminal_rt0" : pixel_capture_mode)
        << ",\"processId\":" << GetCurrentProcessId() << ",\"present\":" << sampled_present
        << ",\"armPresentThreadId\":" << arm_present_thread << ",\"sampledPresentThreadId\":" << sampled_present_thread
        << ",\"width\":" << size.width << ",\"height\":" << size.height
        << ",\"drawCount\":" << draw_count << ",\"drawIndexedCount\":" << indexed_count
        << ",\"deferredDrawsObserved\":" << deferred << ",\"detailRowsDropped\":" << (draw_count + indexed_count - rows.size())
        << ",\"recognizedLiveTextures\":" << textures.size();
    if (rearm_sidecar) out << ",\"sessionShot\":" << session_shot;
    if (identity_cache) {
        const auto incomplete = std::count_if(identity_rows.begin(), identity_rows.end(), [](const auto &row) {
            return row.incomplete_reason != nullptr;
        });
        const auto &session = draw_identity::session_ids().session;
        const bool complete = !session.empty() && !incomplete && !deferred && !identity_indirect_draws &&
                              !identity_deferred_submissions &&
                              size_t(draw_count) + indexed_count == rows.size();
        out << ",\"drawIdentityVersion\":" << draw_identity::version
            << ",\"drawIdentitySession\":" << std::quoted(session)
            << ",\"drawIdentityStatus\":" << std::quoted(complete ? "complete" : "incomplete")
            << ",\"drawIdentityBindingBudget\":" << draw_identity::binding_budget
            << ",\"drawIdentityIncompleteRows\":" << incomplete
            << ",\"indirectDrawsObserved\":" << identity_indirect_draws
            << ",\"deferredSubmissionsObserved\":" << identity_deferred_submissions;
    }
}

void write_report(const api::resource_desc &back_buffer) {
    std::ostringstream out;
    write_report_header(out, back_buffer);
    if (identity_cache) write_terminal(out, pixel_captures[terminal_index]);
    if (requested_multi.count) write_multi_report(out, snapshot_multi_selection(), rows, identity_rows, pixel_captures);
    else if (is_pair_request()) write_draw_pair(out, pixel_captures[requested_pair_index], pixel_captures[terminal_index]);
    if (draw_packet_enabled && !fan_active && !identity_cache) {
        write_packet_selection(out);
        write_packet_metadata(out);
    }
    if (whole_tower && !fan_active && !identity_cache) {
        out << ",\"wholeTowerMode\":true,\"wholeTowerBudget\":{\"maxDrawPairs\":" << terminal_index
            << ",\"earlyInventoryLimit\":" << early_slots << ",\"lateInventoryLimit\":" << late_slots
            << ",\"neighborLimit\":" << neighbor_slots << ",\"neighborDistance\":" << neighbor_distance
            << ",\"borrowedEarlySlots\":" << late_budget_borrowed
            << ",\"earlyInventoryDropped\":" << early_budget_dropped << ",\"lateInventoryDropped\":" << late_budget_dropped
            << ",\"neighborDropped\":" << neighbor_budget_dropped << '}';
        write_terminal(out, pixel_captures[terminal_index]);
    }
    if (fan_active) {
        const auto capture_failed = [](const pixel_capture &capture) {
            return (capture.sequence || capture.terminal) &&
                   (!capture.status || std::strcmp(capture.status, "captured") != 0);
        };
        const bool incomplete = sampled_present && std::any_of(pixel_captures.begin(), pixel_captures.end(), capture_failed);
        out << ",\"fanCast\":{\"status\":" << std::quoted(incomplete ? "readback_incomplete" : fan_status)
            << ",\"asset\":\"vfx/monster/gimmick3/eff/n4gb_b_g02c0a1.avfx\""
            << ",\"assetSha256\":" << std::quoted(fan_inventory::avfx_sha256)
            << ",\"timeoutMs\":" << fan_timeout_ms << ",\"elapsedMs\":" << fan_elapsed
            << ",\"waitedPresents\":" << fan_waited_presents << ",\"textureMatchedDraws\":" << fan_identified_draws
            << ",\"recognizedLiveTextures\":" << fan_textures.size()
            << ",\"rejectedAnchorDraws\":" << fan_rejected_draws << ",\"budgetDroppedDraws\":" << fan_budget_dropped
            << ",\"stagedCoverageDraws\":" << fan_staged_draws[0] << ",\"stagedLightningDraws\":" << fan_staged_draws[1]
            << ",\"stagedDecalAddDraws\":" << fan_staged_draws[2]
            << ",\"observationEntriesDropped\":" << fan_observations_dropped;
        if (sampled_present) {
            out << ",\"qualification\":" << std::quoted(fan_status)
                << ",\"anchors\":{\"coverageSequence\":" << fan_coverage_sequence
                << ",\"lightningSequence\":" << fan_lightning_sequence
                << ",\"shareTarget\":" << fan_anchors_share_target << '}';
        }
        write_fan_observations(out);
        if (fan_packet_requested) write_fan_coverage_packet(out);
        if (fan_light_packets_requested) write_fan_light_packets(out);
        out << '}';
        if (sampled_present) write_terminal(out, pixel_captures[terminal_index]);
        if (fan_packet_requested || fan_light_packets_requested) write_packet_metadata(out);
    }
    write_events(out, rows, pixel_captures, fan_active, identity_cache ? &identity_rows : nullptr, is_pair_request(), whole_tower);
    if (!publish_new(report_path, out.str())) log::message(log::level::error, "Draw probe could not publish a new report.");
}

#include "multi_cpu_publication.hpp"

void finish_report(api::command_list *list, bool in_present_callback) {
    if (!report_pending.load()) return;
    std::array<ComPtr<ID3D11Texture2D>, pixel_captures.size() * 2> abandoned_copies;
    std::unique_lock lock(gate);
    if (!report_pending || readback_in_progress) return;

    const uint64_t now = GetTickCount64();
    const uint64_t cookie = list && list == immediate ? thread_cookie() : 0;
    std::array<bool, pixel_captures.size()> reads{};
    if (cookie && !readback_cancelled && now < readback_deadline) {
        for (size_t i = 0; i < pixel_captures.size(); ++i) {
            const auto &capture = pixel_captures[i];
            reads[i] = capture.before && capture.producer_cookie == cookie && now >= capture.next_poll;
        }
    }
    if (std::any_of(reads.begin(), reads.end(), [](bool read) { return read; })) {
        // Present may run on a different thread. Do the immediate-context maps
        // only on the thread which queued this pair on this same context.
        readback_in_progress = true;
        const bool protected_present_readback = in_present_callback && (whole_tower || fan_active || identity_cache);
        lock.unlock();
        auto *context = reinterpret_cast<ID3D11DeviceContext *>(list->get_native());
        const auto flags = in_present_callback && !protected_present_readback ? 0 : D3D11_MAP_FLAG_DO_NOT_WAIT;
        native_draw_scope native_scope(context, protected_present_readback);
        for (size_t i = 0; i < reads.size(); ++i) {
            if (!reads[i]) continue;
            auto &capture = pixel_captures[i];
            capture.readback_thread = GetCurrentThreadId();
            capture.next_poll = now + 8;
            const auto start_us=capture.conditional_pair ? conditional_input::clock_us() : 0;
            const auto status = protected_present_readback && !native_scope.protected_context() ?
                "unsupported_present_context_threading" :
                publish_pixels(context, capture, flags, report_path, fan_active || is_pair_request(),
                               (requested_multi.count || requested_conditional) ? &multi_cpu_planes[i] : nullptr);
            if (capture.conditional_pair) {
                ++capture.conditional_read_polls;
                capture.conditional_max_read_us=std::max(capture.conditional_max_read_us,conditional_input::clock_us()-start_us);
            }
            if (!status) continue; // The GPU still owns a staging copy. Try on a later draw.
            capture.status = status;
            if ((!requested_multi.count && !requested_conditional) || std::strcmp(status,"captured"))
                std::string{}.swap(capture.packet_bytes);
            capture.before.Reset();
            capture.after.Reset();
        }
        lock.lock();
        readback_in_progress = false;
    }

    if (readback_cancelled || GetTickCount64() >= readback_deadline) {
        for (size_t i = 0; i < pixel_captures.size(); ++i) {
            auto &capture = pixel_captures[i];
            if (!capture.before) continue;
            capture.status = readback_cancelled ? "readback_swapchain_destroyed" :
                (capture.readback_thread ? "staging_read_timed_out" : "readback_draw_thread_not_seen");
            std::string{}.swap(capture.packet_bytes);
            abandoned_copies[i * 2] = std::move(capture.before);
            abandoned_copies[i * 2 + 1] = std::move(capture.after);
        }
    }
    if (std::any_of(pixel_captures.begin(), pixel_captures.end(), [](const auto &capture) { return bool(capture.before); })) return;
    report_pending = false;
    std::unique_ptr<multi_publication> multi_job;
    if (requested_multi.count || requested_conditional) {
        // All GPU resources have been mapped or abandoned, and no other producer can
        // enter this take. Prepare potentially throwing allocations before moving data.
        try { multi_job = detach_multi_publication(); }
        catch (...) {
            // A final report is the commit marker. Without a complete owned job,
            // leave this shot uncommitted rather than doing disk I/O at teardown.
            multi_cpu_planes={};
            OutputDebugStringA("Multi-key CPU snapshot unavailable.\n");
        }
        if (multi_job) multi_publication_active.store(true, std::memory_order_release);
    } else write_report(sampled_back_buffer);
    rows.clear();
    identity_rows.clear();
    identity_cache.reset();
    requested_pair_ordinal = 0;
    requested_pair_packet = false;
    requested_conditional = false;
    requested_stencil_diagnostic = false;
    requested_draw_key = 0; matched_key_ordinal = 0; key_order_uncertain = false;
    requested_multi = {}; multi_matches = 0; multi_watching = false;
    identity_indirect_draws = identity_deferred_submissions = 0;
    fan_active = false;
    if (rearm_sidecar) {
        // The sampled interval is closed and all staging resources are detached.
        // Resource and shader identity tracking spans session shots.
        pixel_captures = {};
        draw_count = indexed_count = deferred = 0;
        early_budget_dropped = late_budget_dropped = neighbor_budget_dropped = late_budget_borrowed = 0;
        immediate = nullptr;
        readback_cancelled = false;
        advance_profile_shot();
        done = false;
    } else {
        textures.clear(); fan_textures.clear(); shader_slots.clear();
    }
    lock.unlock();
    if (multi_job) submit_multi_publication(std::move(multi_job));
}

void detach_sampled_identities(std::array<surface_identity, pixel_captures.size()> &identities,
                               decltype(pixel_captures) &captures) {
    // Hold strong references within this frame so that COM handle reuse cannot
    // merge unrelated resources or views. Release them before DXGI presents.
    for (size_t i = 0; i < captures.size(); ++i) {
        auto &capture = captures[i];
        if (!capture.identity.texture) continue;
        capture.resource_id = static_cast<unsigned>(i + 1);
        if (capture.identity.view) capture.view_id = static_cast<unsigned>(i + 1);
        for (size_t j = 0; j < i; ++j) {
            if (capture.identity.texture.Get() == identities[j].texture.Get()) capture.resource_id = captures[j].resource_id;
            if (capture.identity.view && capture.identity.view.Get() == identities[j].view.Get())
                capture.view_id = captures[j].view_id;
        }
        identities[i] = std::move(capture.identity);
    }
}

struct fan_anchors {
    const pixel_capture *coverage = nullptr, *lightning = nullptr;
};

fan_anchors select_fan_anchors() {
    fan_anchors best;
    int best_rank = -1;
    for (unsigned i = 0; i < fan_coverage_slots; ++i) {
        const auto &coverage = pixel_captures[i];
        if (!coverage.before) continue;
        for (unsigned j = fan_coverage_slots; j < fan_add_begin; ++j) {
            const auto &lightning = pixel_captures[j];
            if (!lightning.before) continue;
            const bool shared = coverage.identity.texture.Get() == lightning.identity.texture.Get();
            const int rank = 2 * (int(coverage.fan_expected_state) + int(lightning.fan_expected_state)) + int(shared);
            if (rank > best_rank) {
                best = {&coverage, &lightning};
                best_rank = rank;
            }
        }
    }
    return best;
}

void discard_fan_frame(decltype(pixel_captures) &discarded) {
    std::swap(pixel_captures, discarded);
    rows.clear();
    draw_count = indexed_count = deferred = 0;
}

void begin_fan_arm(arm_request request) {
    fan_active = true;
    fan_status = first_fan_stage_failure = nullptr;
    fan_unreflected_draws = 0;
    fan_packet_requested = request == arm_request::fan_coverage_packet;
    fan_light_packets_requested = request == arm_request::fan_light_packets;
    fan_light_packet_sequences = {};
    fan_packet_attempt_present = 0;
    fan_packet_attempt_sequence = 0;
    fan_packet_attempt_detail.clear();
    fan_started = GetTickCount64();
    fan_deadline = fan_started + fan_timeout_ms;
    fan_waited_presents = fan_rejected_draws = fan_budget_dropped = 0;
    fan_observations_dropped = fan_identified_draws = 0;
    fan_staged_draws = {};
    fan_coverage_sequence = fan_lightning_sequence = 0;
    fan_anchors_share_target = false;
    fan_observations.clear();
}

#include "fan_sequence_capture.hpp"
#include "fan_operation_sequence.hpp"

bool reject_operation_indirect(api::command_list *list, api::indirect_command type, api::resource, uint64_t, uint32_t, uint32_t) {
    if (!recording.load() || (type != api::indirect_command::draw && type != api::indirect_command::draw_indexed)) return false;
    std::lock_guard lock(gate);
    if (recording && identity_cache && immediate && list->get_device() == immediate->get_device()) ++identity_indirect_draws;
    if (operation_mode && immediate && list->get_device() == immediate->get_device()) {
        if (waiting_for_operation_trigger()) operation_capture.trigger.unobserved = true;
        else stop_operation("operation_indirect_draw_unobserved", presents + 1);
    }
    return false;
}

void observe_secondary_list(api::command_list *list, api::command_list *) {
    if (!recording.load()) return;
    std::lock_guard lock(gate);
    // The same ReShade event fires when a deferred context finishes recording.
    // Only the immediate context executing it affects the sampled interval.
    if (recording && identity_cache && list == immediate) ++identity_deferred_submissions;
}

#include "multi_burst.hpp"

void on_present(api::command_queue *queue, api::swapchain *swapchain, const api::rect *,
                const api::rect *, uint32_t, const api::rect *) {
    if ((done.load() && !report_pending.load() && !rearm_sidecar.load()) ||
        queue->get_device()->get_api() != api::device_api::d3d11) return;
    LARGE_INTEGER present_time{};
    QueryPerformanceCounter(&present_time);
    std::unique_lock lock(gate);
    if (!chain) chain = swapchain;
    if (swapchain != chain) return;
    ++presents;
    if (multi_publication_active.load(std::memory_order_acquire)) return;
    if (burst.output) {
        if (burst.busy) { burst.retired=true; return; }
        try {
            if (burst.output->count<burst_length) capture_burst_frame(lock,queue,swapchain,present_time.QuadPart);
            else drain_burst(lock,queue,present_time.QuadPart);
        } catch (...) {
            if (!lock.owns_lock()) lock.lock();
            burst.busy=false;
            if (burst.output) finish_burst(lock,"capture_allocation_failed");
        }
        return;
    }
    if (operation_capture.active) {
        operation_present(lock, queue, swapchain, present_time.QuadPart);
        return;
    }
    if (sequence_capture.active) {
        sequence_present(lock, queue, swapchain, present_time.QuadPart);
        return;
    }
    if (done) {
        const bool read_on_present = whole_tower || fan_active || identity_cache;
        auto *list = read_on_present ? queue->get_immediate_command_list() : nullptr;
        lock.unlock();
        finish_report(list, read_on_present);
        return;
    }
    if (recording) {
        decltype(pixel_captures) discarded;
        bool terminal_needed = whole_tower || identity_cache;
        const bool pair_mode = is_pair_request();
        bool sampled = true;
        if (fan_active) {
            ++fan_waited_presents;
            const uint64_t now = GetTickCount64();
            const auto anchors = select_fan_anchors();
            const bool light_interval = fan_light_packet_sequences[0] || fan_light_packet_sequences[1];
            terminal_needed = false;
            if (read_request() == arm_request::cancel_fan) fan_status = "cancelled";
            else if (now >= fan_deadline) fan_status = "timed_out";
            else if (fan_light_packets_requested ? light_interval : anchors.coverage != nullptr) {
                if (fan_light_packets_requested) fan_status = "captured_light_interval";
                else fan_status = anchors.coverage->fan_expected_state && anchors.lightning->fan_expected_state ?
                                  "captured" : "observed_variant";
                if (anchors.coverage) {
                    fan_coverage_sequence = anchors.coverage->sequence;
                    fan_lightning_sequence = anchors.lightning->sequence;
                    fan_anchors_share_target = anchors.coverage->identity.texture.Get() == anchors.lightning->identity.texture.Get();
                }
                terminal_needed = true;
            }
            if (!terminal_needed) discard_fan_frame(discarded);
            if (!fan_status) {
                lock.unlock();
                return;
            }
            fan_elapsed = now - fan_started;
            sampled = terminal_needed;
            stop_request_watch();
            std::sort(rows.begin(), rows.end(), [](const auto &a, const auto &b) {
                return a.draw_ordinal < b.draw_ordinal;
            });
        }
        recording = false;
        done = true;
        sampled_present = sampled ? presents : 0;
        sampled_present_thread = sampled ? GetCurrentThreadId() : 0;
        auto *sampled_list = immediate;
        for (auto &capture : pixel_captures) {
            if (capture.sequence && !capture.status) capture.status = "capture_crossed_present";
        }
        lock.unlock();
        const auto back_buffer = swapchain->get_device()->get_resource_desc(swapchain->get_current_back_buffer());
        pixel_capture terminal;
        std::array<surface_identity, pixel_captures.size()> identities;
        if (terminal_needed) {
            terminal.terminal = true;
            terminal.producer_cookie = thread_cookie();
            terminal.status = stage_terminal(sampled_list == queue->get_immediate_command_list() ? sampled_list : nullptr,
                                             swapchain, terminal, {}, pair_mode);
        }
        lock.lock();
        if (terminal_needed) {
            pixel_captures[terminal_index] = std::move(terminal);
            detach_sampled_identities(identities, pixel_captures);
        }
        sampled_back_buffer = back_buffer;
        readback_deadline = GetTickCount64() + 3000;
        report_pending = true;
        lock.unlock();
        identities = {};
        finish_report(sampled_list, true);
        return;
    }
    if (manual && request_token.empty()) {
        if (!announce_ready()) {
            done = true;
            rearm_sidecar = false;
            stop_request_watch();
            log::message(log::level::error, "Draw probe needs unused report and ready paths on a local drive.");
        }
        return;
    }
    unsigned pair_ordinal = 0;
    uint64_t draw_key = 0;
    multi_request multi;
    const auto request = manual ? read_request(&pair_ordinal, &draw_key, &multi) :
        (presents == target_present - 1 ? arm_request::tower : arm_request::none);
    if (request==arm_request::draw_burst) {
        try { start_burst(queue->get_immediate_command_list(),multi); }
        catch (...) {
            if (burst.output) finish_burst(lock,"burst_start_failed");
            else advance_profile_shot();
        }
        return;
    }
    const bool generic = request == arm_request::generic_manual60;
    const bool auto_start = request == arm_request::fan_auto60 || request == arm_request::tower_auto60;
    const bool manual_stop = request == arm_request::fan_manual60 || request == arm_request::tower_manual60 || generic;
    const bool tower_sequence = request == arm_request::tower_ground_paced60 || request == arm_request::tower_auto60 ||
                                request == arm_request::tower_manual60;
    const bool paced_operation = request == arm_request::fan_sequence_paced60 || tower_sequence || auto_start || manual_stop;
    const bool operation = request == arm_request::fan_sequence_fast || paced_operation;
    const bool identity_request = request == arm_request::draw_identity || request == arm_request::draw_pair ||
                                  request == arm_request::draw_pair_packet || request == arm_request::draw_key ||
                                  request == arm_request::draw_key_packet || request == arm_request::conditional_ordinal || request == arm_request::conditional_key ||
                                  request == arm_request::stencil_key || request == arm_request::stencil_ordinal;
    if (request == arm_request::tower || identity_request || request == arm_request::fan ||
        request == arm_request::fan_coverage_packet || request == arm_request::fan_light_packets ||
        request == arm_request::fan_sequence || request == arm_request::fan_sequence_full ||
        operation) {
        if (request == arm_request::tower || identity_request) stop_request_watch();
        else if (!tower_sequence && !generic) begin_fan_arm(request);
        immediate = queue->get_immediate_command_list();
        arm_present_thread = GetCurrentThreadId();
        if (operation) {
            operation_mode = true;
            tower_operation_mode = tower_sequence;
            generic_operation_mode = generic;
            if (generic) {
                generic_identity_cache = std::make_shared<draw_identity::frame_cache>();
                generic_frame_counters = {};
                generic_first_sampled = false;
                generic_first_blend_keys.clear();
                generic_incomplete_reasons.clear();
            }
            begin_operation(lock, swapchain, present_time.QuadPart, paced_operation, tower_sequence, auto_start, manual_stop,
                            generic ? &requested_generic_keys : nullptr, manual_stop && requested_reference,
                            manual_stop && requested_reference && requested_stage,
                            manual_stop && requested_reference && requested_continuous);
            requested_reference = requested_stage = requested_continuous = false;
        } else {
            if (identity_request) {
                requested_pair_packet = request == arm_request::draw_pair_packet || request == arm_request::draw_key_packet;
                requested_stencil_diagnostic = request == arm_request::stencil_key || request == arm_request::stencil_ordinal;
                requested_conditional = request == arm_request::conditional_ordinal || request == arm_request::conditional_key || requested_stencil_diagnostic;
                requested_draw_key = draw_key;
                requested_multi = multi; multi_watching = multi.count != 0;
                requested_pair_ordinal = pair_ordinal;
                identity_cache = std::make_shared<draw_identity::frame_cache>();
                rows.reserve(max_rows);
                identity_rows.reserve(max_rows);
                // Identity sampling can use the sidecar without enabling a
                // known-effect capture mode. The first identity arm enables
                // subsequent shot-specific ready files for this session.
                if (!profile_report_base.empty()) rearm_sidecar = true;
            }
            recording = true;
            if (request == arm_request::fan_sequence || request == arm_request::fan_sequence_full)
                begin_sequence(present_time.QuadPart, request == arm_request::fan_sequence_full, swapchain);
        }
    } else if ((fan_enabled || whole_tower) && request == arm_request::none) {
        idle_present_qpc.observe(presents, present_time.QuadPart);
    }
}
void destroy_swapchain(api::swapchain *swapchain, bool) {
    if (done.load() && !report_pending.load() && !rearm_sidecar.load()) return;
    decltype(pixel_captures) completed_captures;
    std::unique_lock lock(gate);
    if (chain != swapchain) return;
    idle_present_qpc = {};
    if (burst.output) {
        chain=nullptr; recording=false; burst.retired=true;
        if (!burst.busy) finish_burst(lock,"swapchain_retired");
        return;
    }
    if (operation_capture.active) {
        auto &s = operation_capture;
        s.retired = true;
        retire_operation_after_draw = true;
        chain = nullptr;
        if (!s.sealed && (s.busy || s.accepting || !s.queued.empty())) {
            const auto fault_present = s.paced ? presents + (presents < UINT_MAX) : s.writer->arm_present + s.observed + 1;
            stop_operation("operation_swapchain_destroyed", fault_present);
        }
        if (!s.busy && !active_fan_callbacks.load()) {
            s.queued.clear();
            seal_operation(true);
            finish_operation(lock);
        }
        return;
    }
    if (sequence_capture.active) {
        sequence_capture.swapchain_retired = true;
        // A fully detached sequence needs only disk completion at this point.
        if (!sequence_capture.finishing && !sequence_capture.fault &&
            (sequence_capture.observed != sequence_capture.target || !sequence_capture.queued.empty())) {
            sequence_capture.fault = "swapchain_destroyed";
            sequence_capture.fault_present = presents;
        }
        chain = nullptr;
        recording = false;
        if (!sequence_capture.busy) finish_sequence(lock);
        return;
    }
    if (done) {
        readback_cancelled = true;
        if (rearm_sidecar) { chain = nullptr; immediate = nullptr; }
        lock.unlock();
        finish_report(nullptr, false);
        return;
    }
    if (recording && fan_active) {
        recording = false;
        done = true;
        chain = nullptr;
        immediate = nullptr;
        fan_status = "swapchain_destroyed";
        fan_elapsed = GetTickCount64() - fan_started;
        sampled_present = sampled_present_thread = 0;
        sampled_back_buffer = {};
        readback_cancelled = true;
        stop_request_watch();
        discard_fan_frame(completed_captures);
        report_pending = true;
        lock.unlock();
        finish_report(nullptr, false);
        return;
    }
    if (recording && is_pair_request()) {
        recording = false;
        done = true;
        chain = nullptr;
        immediate = nullptr;
        sampled_present = sampled_present_thread = 0;
        sampled_back_buffer = {};
        readback_cancelled = true;
        pixel_captures[terminal_index].status = "swapchain_destroyed";
        if (auto &pair = pixel_captures[requested_pair_index]; pair.sequence && !pair.status)
            pair.status = "swapchain_destroyed";
        report_pending = true;
        lock.unlock();
        finish_report(nullptr, false);
        return;
    }
    if (manual && recording) {
        if (!rearm_sidecar) done = true;
        log::message(log::level::error, "The sampled swapchain changed during this frame.");
    }
    recording = false; chain = nullptr; immediate = nullptr;
    if (rearm_sidecar && !request_token.empty()) advance_profile_shot();
    if (!rearm_sidecar) presents = 0;
    draw_count = indexed_count = deferred = 0;
    early_budget_dropped = late_budget_dropped = neighbor_budget_dropped = late_budget_borrowed = 0;
    rows.clear();
    identity_rows.clear();
    identity_cache.reset();
    requested_pair_ordinal = 0;
    requested_pair_packet = false;
    requested_conditional = false;
    requested_stencil_diagnostic = false;
    requested_draw_key = 0; matched_key_ordinal = 0; key_order_uncertain = false;
    requested_multi = {}; multi_matches = 0; multi_watching = false;
    identity_indirect_draws = identity_deferred_submissions = 0;
    std::swap(pixel_captures, completed_captures);
}
} // namespace

extern "C" __declspec(dllexport) const char *NAME = "Green Screen draw probe";
extern "C" __declspec(dllexport) const char *DESCRIPTION = "Records one D3D11 present interval in an isolated test host.";
namespace {
std::atomic<bool> registered_with_host = false;
std::atomic<HMODULE> registration_host = nullptr;
bool configuration_checked = false;
bool callbacks_enabled = false;
}

// ReShade can retire its last device while a CPU-only writer still holds a module
// reference. Unregister at host shutdown instead of waiting for DLL_PROCESS_DETACH.
// Reopening a device while that reference exists registers the same session again.
extern "C" __declspec(dllexport) bool AddonInit(HMODULE module, HMODULE host) {
    // The ReShade 6.8 SDK caches function addresses for the image's lifetime.
    // A pinned image may rejoin the same host, but cannot bind a different runtime.
    const auto known = registration_host.load(std::memory_order_acquire);
    if (host && known && host != known) return false;
    if (registered_with_host.load(std::memory_order_acquire)) return true;
    if (!register_addon(module, host)) return false;
    registration_host.store(reshade::internal::get_reshade_module_handle(), std::memory_order_release);
    if (!configuration_checked) {
        bool allow_profile = false;
        callbacks_enabled = configure_environment(allow_profile);
        if (allow_profile) {
            const auto executable = module_path().filename().wstring();
            if (fixture_host(executable) || test_client_host(executable)) {
                profile_module = module;
                done = true;
            }
        }
        callbacks_enabled |= profile_module != nullptr;
        configuration_checked = true;
    }
    if (profile_module) register_event<addon_event::init_device>(init_profile);
    if (callbacks_enabled) {
        register_event<addon_event::init_resource>(init_texture);
        register_event<addon_event::destroy_resource>(destroy_texture);
        register_event<addon_event::init_pipeline>(init_pipeline);
        register_event<addon_event::destroy_pipeline>(destroy_pipeline);
        register_event<addon_event::destroy_device>(destroy_device);
        register_event<addon_event::draw>(on_draw);
        register_event<addon_event::draw_indexed>(on_indexed);
        register_event<addon_event::draw_or_dispatch_indirect>(reject_operation_indirect);
        register_event<addon_event::execute_secondary_command_list>(observe_secondary_list);
        register_event<addon_event::dispatch>(observed_mutation);
        register_event<addon_event::copy_resource>(observed_mutation);
        register_event<addon_event::copy_buffer_to_texture>(observed_mutation);
        register_event<addon_event::copy_texture_region>(observed_mutation);
        register_event<addon_event::resolve_texture_region>(observed_mutation);
        register_event<addon_event::clear_render_target_view>(observed_mutation);
        register_event<addon_event::clear_depth_stencil_view>(observed_mutation);
        register_event<addon_event::clear_unordered_access_view_uint>(observed_mutation);
        register_event<addon_event::clear_unordered_access_view_float>(observed_mutation);
        register_event<addon_event::map_texture_region>(observed_mutation_void);
        register_event<addon_event::unmap_texture_region>(observed_mutation_void);
        register_event<addon_event::update_texture_region>(observed_mutation);
        register_event<addon_event::update_texture_region_command>(observed_mutation);
        register_event<addon_event::generate_mipmaps>(observed_mutation);
        register_event<addon_event::begin_query>(begin_graphics_query);
        register_event<addon_event::end_query>(end_graphics_query);
        register_event<addon_event::present>(on_present);
        register_event<addon_event::destroy_swapchain>(destroy_swapchain);
    }
    registered_with_host.store(true, std::memory_order_release);
    return true;
}

extern "C" __declspec(dllexport) void AddonUninit(HMODULE module, HMODULE host) {
    if (host && host != registration_host.load(std::memory_order_acquire)) return;
    if (registered_with_host.exchange(false, std::memory_order_acq_rel))
        unregister_addon(module, host);
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID reserved) {
    if (reason == DLL_PROCESS_ATTACH) return AddonInit(module, nullptr) ? TRUE : FALSE;
    if (reason == DLL_PROCESS_DETACH) {
        // Other threads may have been terminated inside the writer's queue
        // during process exit. Let Windows reclaim it without invoking its
        // destructors under the loader lock. Dynamic unload is module-pinned
        // while any callback is outstanding.
        if (reserved) sequence_capture.writer.release();
        stop_request_watch();
        AddonUninit(module, nullptr);
        // At process exit Windows closes the last handle and deletes the file.
        if (!reserved) dp::close_shader_cache();
    }
    return TRUE;
}
