#pragma once

// Live signature order from m0119 ground preview at Presents 194824 and
// 195923. Texture IDs refer to tower_texture_inventory.hpp. Several IDs
// are shared by another asset, so the full ordered group is required.
namespace tower_ground {
constexpr char asset[] = "vfx/omen/eff/m0119_trap_01t.avfx";
constexpr char asset_sha256[] = "84cac894154232a3c63c39282341160de63c130126919c25a178eb59038cbfc5";
constexpr unsigned max_edge = 3072;
constexpr uint64_t max_pixels = 4194304;
constexpr unsigned max_frames = 900;
constexpr unsigned textures = 0x3cf;

enum class role { coverage, screen, add };
struct signature {
    unsigned definition, indices, texture_count;
    std::array<unsigned, 3> ps_slots;
    role blend;
};
constexpr std::array<signature, 8> draws{{
    {2, 1152, 2, {6, 7, 0}, role::add},
    {1,  480, 3, {0, 1, 2}, role::screen},
    {3,  288, 2, {3, 1, 0}, role::add},
    {4,    6, 1, {6, 0, 0}, role::add},
    {6,   36, 2, {2, 7, 0}, role::coverage},
    {5,   36, 2, {0, 8, 0}, role::coverage},
    {7,  108, 2, {9, 8, 0}, role::add},
    {0, 1152, 2, {0, 8, 0}, role::screen},
}};
constexpr unsigned complete_mask = (1u << draws.size()) - 1;

constexpr bool valid_target(unsigned width, unsigned height) {
    return width && height && width <= max_edge && height <= max_edge &&
           uint64_t(width) * height <= max_pixels;
}

bool matches_blend(role mode, const D3D11_RENDER_TARGET_BLEND_DESC &blend) {
    const bool coverage = mode == role::coverage;
    const auto source = mode == role::screen ? D3D11_BLEND_ONE : D3D11_BLEND_SRC_ALPHA;
    const auto destination = coverage ? D3D11_BLEND_INV_SRC_ALPHA :
        mode == role::screen ? D3D11_BLEND_INV_SRC_COLOR : D3D11_BLEND_ONE;
    return blend.BlendEnable && blend.SrcBlend == source && blend.DestBlend == destination &&
           blend.BlendOp == D3D11_BLEND_OP_ADD && blend.SrcBlendAlpha == (coverage ? D3D11_BLEND_ONE : D3D11_BLEND_ZERO) &&
           blend.DestBlendAlpha == (coverage ? D3D11_BLEND_INV_SRC_ALPHA : D3D11_BLEND_ONE) &&
           blend.BlendOpAlpha == D3D11_BLEND_OP_ADD && blend.RenderTargetWriteMask == D3D11_COLOR_WRITE_ENABLE_ALL;
}

int classify(const draw &row) {
    if (!row.reflected || !row.args.indexed || row.args.instances != 1 || row.args.first_element ||
        row.args.base_vertex || row.args.first_instance)
        return -1;
    for (unsigned i = 0; i < draws.size(); ++i) {
        const auto &candidate = draws[i];
        if (candidate.indices != row.args.count || row.matches.size() != candidate.texture_count ||
            !matches_blend(candidate.blend, row.blend)) continue;
        bool textures_match = true;
        for (unsigned slot = 0; slot < candidate.texture_count; ++slot)
            textures_match &= row.matches[slot].slot == slot && row.matches[slot].texture == candidate.ps_slots[slot];
        if (textures_match) return static_cast<int>(i);
    }
    return -1;
}

bool could_match(const draw_arguments &args) {
    return args.indexed && args.instances == 1 && !args.first_element && !args.base_vertex && !args.first_instance &&
        std::any_of(draws.begin(), draws.end(), [&](const signature &candidate) { return candidate.indices == args.count; });
}

struct group {
    unsigned mask = 0;
    int previous = -1;
    unsigned missing() const { return mask ? (complete_mask ^ mask) : 0; }
    const char *error_for(int member) const {
        if (member < 0) return "operation_tower_unrecognized_candidate";
        if (mask & (1u << member)) return "operation_tower_multiple_or_duplicate_groups";
        if (member < previous) return "operation_tower_out_of_order_group";
        return nullptr;
    }
    void accept(int member) {
        mask |= 1u << member;
        previous = member;
    }
};
} // namespace tower_ground
