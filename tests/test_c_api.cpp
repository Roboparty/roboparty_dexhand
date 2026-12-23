// SPDX-License-Identifier: GPL-3.0
// Copyright (C) 2026 Duanle

#include <rphand/rphand_c.h>

#include <cstddef>
#include <cstdint>
#include <cstring>
#include <iostream>
#include <type_traits>

namespace {

int g_failures = 0;

void check(bool cond, const char* expr, int line) {
    if (!cond) {
        std::cerr << "[FAIL] line " << line << ": " << expr << '\n';
        ++g_failures;
    }
}

#define CHECK(expr) check((expr), #expr, __LINE__)

void test_abi_layout() {
    CHECK(rphand_c_abi_version() == RPHAND_C_ABI_VERSION);
    CHECK(rphand_c_abi_version() == 1u);

    static_assert(std::is_standard_layout_v<RphandHandStateC>);
    static_assert(std::is_trivially_copyable_v<RphandHandStateC>);
    static_assert(std::is_standard_layout_v<RphandStateSnapshotC>);
    static_assert(std::is_trivially_copyable_v<RphandStateSnapshotC>);
    static_assert(std::is_standard_layout_v<RphandSdkErrorC>);
    static_assert(std::is_trivially_copyable_v<RphandSdkErrorC>);
    static_assert(std::is_standard_layout_v<RphandDeviceInfoC>);
    static_assert(std::is_trivially_copyable_v<RphandDeviceInfoC>);
    static_assert(std::is_standard_layout_v<RphandJointSpecC>);
    static_assert(std::is_trivially_copyable_v<RphandJointSpecC>);
    static_assert(std::is_standard_layout_v<RphandCommandResultC>);
    static_assert(std::is_trivially_copyable_v<RphandCommandResultC>);
    static_assert(std::is_standard_layout_v<RphandBuildInfoC>);
    static_assert(std::is_trivially_copyable_v<RphandBuildInfoC>);

    CHECK(sizeof(RphandConnectionOptionsC) == (sizeof(void*) == 8 ? 64u : 56u));
    CHECK(sizeof(RphandHandStateC) == 152);
    CHECK(sizeof(RphandHandSampleC) == 160);
    CHECK(sizeof(RphandStateSnapshotC) == 224);
    CHECK(sizeof(RphandSdkErrorC) == 608);
    CHECK(sizeof(RphandDeviceInfoC) == 344);
    CHECK(sizeof(RphandJointSpecC) == 384);
    CHECK(sizeof(RphandCommandResultC) == 648);
    CHECK(sizeof(RphandBuildInfoC) == 212);

    CHECK(offsetof(RphandHandStateC, feedback_valid) == 126);
    CHECK(offsetof(RphandStateSnapshotC, quality) == 180);
    CHECK(offsetof(RphandSdkErrorC, code) == 4);
    CHECK(offsetof(RphandCommandResultC, error) == 40);
}

void test_static_queries() {
    const int32_t ver_len = rphand_sdk_version(nullptr, 0);
    CHECK(ver_len > 0);
    char ver_buf[64]{};
    CHECK(rphand_sdk_version(ver_buf, static_cast<int32_t>(sizeof(ver_buf))) == ver_len);
    CHECK(std::strlen(ver_buf) == static_cast<std::size_t>(ver_len));

    RphandBuildInfoC info{};
    CHECK(rphand_sdk_build_info(&info) == 1);
    CHECK(std::strcmp(info.protocol_version, "rev13") == 0);
    CHECK(std::strcmp(info.license, "GPL-3.0") == 0);

    RphandJointSpecC specs[6]{};
    CHECK(rphand_dh116s_joint_specs(RPHAND_DIR_RIGHT, specs) == 1);
    int32_t total_dof = 0;
    for (int i = 0; i < 6; ++i) {
        CHECK(specs[i].axis_id == i + 1);
        total_dof += specs[i].mechanical_dof_coupled;
    }
    CHECK(total_dof == 11);

    CHECK(rphand_default_scan_baudrates(nullptr, 0) == 6);
}

void test_handle_lifecycle() {
    CHECK(rphand_is_connected(nullptr) == 0);
    CHECK(rphand_enable(nullptr, 0) < 0);
    CHECK(rphand_estop(nullptr, 0) < 0);
    rphand_destroy(nullptr);

    rphand_hand_t* h = rphand_create();
    CHECK(h != nullptr);
    CHECK(rphand_is_connected(h) == 0);
    CHECK(rphand_get_lifecycle_state(h) == RPHAND_LIFECYCLE_DISCONNECTED);

    CHECK(rphand_connect(h, nullptr) < 0);
    RphandConnectionOptionsC opts{};
    opts.backend = RPHAND_BACKEND_GSUSB_WINUSB;
    opts.serial = "";
    opts.node_id = 1;
    opts.bitrate = 1000000;
    opts.data_bitrate = 5000000;
    opts.arb_sample_point = 0.80;
    opts.data_sample_point = 0.75;
    opts.feedback_divider = 20;
    CHECK(rphand_connect(h, &opts) == 0);
    CHECK(rphand_is_connected(h) == 0);

    CHECK(rphand_enable(h, 0) == 0);
    CHECK(rphand_stop(h, 0) == 0);
    CHECK(rphand_set_positions(h, nullptr) < 0);

    RphandHandStateC st{};
    CHECK(rphand_get_state(h, &st) == 1);
    CHECK(st.feedback_valid == 0);

    RphandStateSnapshotC snap{};
    CHECK(rphand_get_state_snapshot(h, &snap) == 1);
    CHECK(snap.quality == RPHAND_STATE_QUALITY_UNINITIALIZED);

    const int32_t json_len = rphand_build_support_bundle_json(h, nullptr, 0);
    CHECK(json_len > 20);

    rphand_prepare_disconnect(h);
    rphand_disconnect(h);
    rphand_destroy(h);
}

}  // namespace

int main() {
    test_abi_layout();
    test_static_queries();
    test_handle_lifecycle();
    if (g_failures > 0) {
        std::cerr << "test_c_api failed with " << g_failures << " error(s)\n";
        return 1;
    }
    return 0;
}
