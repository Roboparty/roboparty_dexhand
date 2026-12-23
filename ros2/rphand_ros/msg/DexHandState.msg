std_msgs/Header header
bool feedback_valid
int32[6] positions
int32[6] velocities
int32[6] currents
bool[6] enabled
bool[6] homed
bool[6] torque_reached
int32[6] fault_codes
# Freshness, quality, and safety state (StateQuality: 0=Uninitialized, 1=Ok, 2=Stale, 3=LinkLost, 4=Fault)
uint8 state_quality
uint64 frame_seq
uint32 feedback_age_ms
bool[6] stopped
bool[6] emergency_stopped
bool temperature_valid
