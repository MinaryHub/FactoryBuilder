use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Mutex;

pub const MAX_DIGITAL_BANKS: usize = 4; // 4 x 64 = 256 DI / 256 DO channels
pub const MAX_DIGITAL_CHANNELS: usize = MAX_DIGITAL_BANKS * 64;
pub const MAX_AXES: usize = 16;
pub const MAX_ANALOG_CHANNELS: usize = 32;

pub const AXIS_FLAG_SERVO_ON: u32 = 1 << 0;
pub const AXIS_FLAG_HOMED: u32 = 1 << 1;
pub const AXIS_FLAG_BUSY: u32 = 1 << 2;
pub const AXIS_FLAG_IN_POS: u32 = 1 << 3;
pub const AXIS_FLAG_ALARM: u32 = 1 << 4;

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct NativeAxisSlot {
    pub actual_pos: f64,
    pub actual_vel: f64,
    pub target_pos: f64,
    pub cmd_vel: f64,
    pub cmd_accel: f64,
    pub status_flags: u32,
    pub active_move_seq: u32,
}

pub struct ProcessImageContext {
    pub di_banks: [AtomicU64; MAX_DIGITAL_BANKS],
    pub do_banks: [AtomicU64; MAX_DIGITAL_BANKS],
    pub estop_latched: AtomicBool,
    pub scan_counter: AtomicU64,
    pub axes: Mutex<[NativeAxisSlot; MAX_AXES]>,
    pub ai_values: Mutex<[f64; MAX_ANALOG_CHANNELS]>,
    pub ao_values: Mutex<[f64; MAX_ANALOG_CHANNELS]>,
}

impl ProcessImageContext {
    pub fn new() -> Self {
        Self {
            di_banks: std::array::from_fn(|_| AtomicU64::new(0)),
            do_banks: std::array::from_fn(|_| AtomicU64::new(0)),
            estop_latched: AtomicBool::new(false),
            scan_counter: AtomicU64::new(0),
            axes: Mutex::new([NativeAxisSlot::default(); MAX_AXES]),
            ai_values: Mutex::new([0.0; MAX_ANALOG_CHANNELS]),
            ao_values: Mutex::new([0.0; MAX_ANALOG_CHANNELS]),
        }
    }
}

#[no_mangle]
pub extern "C" fn fb_hal_create() -> *mut ProcessImageContext {
    Box::into_raw(Box::new(ProcessImageContext::new()))
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_destroy(ctx: *mut ProcessImageContext) {
    if !ctx.is_null() {
        drop(Box::from_raw(ctx));
    }
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_read_di_mask(ctx: *const ProcessImageContext) -> u64 {
    fb_hal_read_di_bank(ctx, 0)
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_read_di_bank(ctx: *const ProcessImageContext, bank: u32) -> u64 {
    if ctx.is_null() || (bank as usize) >= MAX_DIGITAL_BANKS {
        return 0;
    }
    (*ctx).di_banks[bank as usize].load(Ordering::Acquire)
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_write_di_bit(
    ctx: *mut ProcessImageContext,
    channel: u32,
    value: bool,
) {
    if ctx.is_null() || (channel as usize) >= MAX_DIGITAL_CHANNELS {
        return;
    }
    let bank = (channel / 64) as usize;
    let bit = 1u64 << (channel % 64);
    if value {
        (*ctx).di_banks[bank].fetch_or(bit, Ordering::AcqRel);
    } else {
        (*ctx).di_banks[bank].fetch_and(!bit, Ordering::AcqRel);
    }
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_read_do_mask(ctx: *const ProcessImageContext) -> u64 {
    fb_hal_read_do_bank(ctx, 0)
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_read_do_bank(ctx: *const ProcessImageContext, bank: u32) -> u64 {
    if ctx.is_null() || (bank as usize) >= MAX_DIGITAL_BANKS {
        return 0;
    }
    (*ctx).do_banks[bank as usize].load(Ordering::Acquire)
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_write_do_bit(
    ctx: *mut ProcessImageContext,
    channel: u32,
    value: bool,
) -> bool {
    if ctx.is_null() || (channel as usize) >= MAX_DIGITAL_CHANNELS {
        return false;
    }
    // L1 Safety Kernel enforcement: block DO writes when E-Stop is latched
    if (*ctx).estop_latched.load(Ordering::Acquire) && value {
        return false;
    }
    let bank = (channel / 64) as usize;
    let bit = 1u64 << (channel % 64);
    if value {
        (*ctx).do_banks[bank].fetch_or(bit, Ordering::AcqRel);
    } else {
        (*ctx).do_banks[bank].fetch_and(!bit, Ordering::AcqRel);
    }
    true
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_read_ai(ctx: *const ProcessImageContext, channel: u32) -> f64 {
    if ctx.is_null() || (channel as usize) >= MAX_ANALOG_CHANNELS {
        return 0.0;
    }
    if let Ok(ai) = (*ctx).ai_values.lock() {
        return ai[channel as usize];
    }
    0.0
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_write_ai(
    ctx: *mut ProcessImageContext,
    channel: u32,
    value: f64,
) {
    if ctx.is_null() || (channel as usize) >= MAX_ANALOG_CHANNELS {
        return;
    }
    if let Ok(mut ai) = (*ctx).ai_values.lock() {
        ai[channel as usize] = value;
    }
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_read_ao(ctx: *const ProcessImageContext, channel: u32) -> f64 {
    if ctx.is_null() || (channel as usize) >= MAX_ANALOG_CHANNELS {
        return 0.0;
    }
    if let Ok(ao) = (*ctx).ao_values.lock() {
        return ao[channel as usize];
    }
    0.0
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_write_ao(
    ctx: *mut ProcessImageContext,
    channel: u32,
    value: f64,
) -> bool {
    if ctx.is_null() || (channel as usize) >= MAX_ANALOG_CHANNELS {
        return false;
    }
    // L1 Safety Kernel enforcement: block non-zero AO outputs while E-Stop is latched
    if (*ctx).estop_latched.load(Ordering::Acquire) && value.abs() > 1e-9 {
        return false;
    }
    if let Ok(mut ao) = (*ctx).ao_values.lock() {
        ao[channel as usize] = value;
        return true;
    }
    false
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_trip_estop(ctx: *mut ProcessImageContext) {
    if ctx.is_null() {
        return;
    }
    (*ctx).estop_latched.store(true, Ordering::Release);
    // Immediately cut off all 256 digital outputs & 32 analog outputs at L1 kernel level
    for bank in (*ctx).do_banks.iter() {
        bank.store(0, Ordering::Release);
    }
    if let Ok(mut ao) = (*ctx).ao_values.lock() {
        for v in ao.iter_mut() {
            *v = 0.0;
        }
    }
    if let Ok(mut axes) = (*ctx).axes.lock() {
        for slot in axes.iter_mut() {
            slot.cmd_vel = 0.0;
            slot.actual_vel = 0.0;
            slot.target_pos = slot.actual_pos;
            slot.status_flags &= !AXIS_FLAG_BUSY;
        }
    }
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_clear_estop(ctx: *mut ProcessImageContext) {
    if ctx.is_null() {
        return;
    }
    (*ctx).estop_latched.store(false, Ordering::Release);
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_is_estop_latched(ctx: *const ProcessImageContext) -> bool {
    if ctx.is_null() {
        return true;
    }
    (*ctx).estop_latched.load(Ordering::Acquire)
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_command_axis_move(
    ctx: *mut ProcessImageContext,
    axis_index: u32,
    target_pos: f64,
    velocity: f64,
    accel: f64,
) -> bool {
    if ctx.is_null() || (axis_index as usize) >= MAX_AXES {
        return false;
    }
    if (*ctx).estop_latched.load(Ordering::Acquire) {
        return false;
    }
    if let Ok(mut axes) = (*ctx).axes.lock() {
        let slot = &mut axes[axis_index as usize];
        slot.target_pos = target_pos;
        slot.cmd_vel = velocity.abs();
        slot.cmd_accel = accel.abs();
        slot.active_move_seq = slot.active_move_seq.wrapping_add(1);
        slot.status_flags |= AXIS_FLAG_SERVO_ON | AXIS_FLAG_BUSY;
        slot.status_flags &= !AXIS_FLAG_IN_POS;
        return true;
    }
    false
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_set_axis_homed(
    ctx: *mut ProcessImageContext,
    axis_index: u32,
    home_pos: f64,
) {
    if ctx.is_null() || (axis_index as usize) >= MAX_AXES {
        return;
    }
    if let Ok(mut axes) = (*ctx).axes.lock() {
        let slot = &mut axes[axis_index as usize];
        slot.actual_pos = home_pos;
        slot.target_pos = home_pos;
        slot.actual_vel = 0.0;
        slot.cmd_vel = 0.0;
        slot.status_flags = AXIS_FLAG_SERVO_ON | AXIS_FLAG_HOMED | AXIS_FLAG_IN_POS;
    }
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_stop_axis(ctx: *mut ProcessImageContext, axis_index: u32) {
    if ctx.is_null() || (axis_index as usize) >= MAX_AXES {
        return;
    }
    if let Ok(mut axes) = (*ctx).axes.lock() {
        let slot = &mut axes[axis_index as usize];
        slot.target_pos = slot.actual_pos;
        slot.cmd_vel = 0.0;
        slot.actual_vel = 0.0;
        slot.status_flags &= !AXIS_FLAG_BUSY;
        slot.status_flags |= AXIS_FLAG_IN_POS;
    }
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_read_axis_slot(
    ctx: *const ProcessImageContext,
    axis_index: u32,
    out_slot: *mut NativeAxisSlot,
) -> bool {
    if ctx.is_null() || out_slot.is_null() || (axis_index as usize) >= MAX_AXES {
        return false;
    }
    if let Ok(axes) = (*ctx).axes.lock() {
        *out_slot = axes[axis_index as usize];
        return true;
    }
    false
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_write_axis_feedback(
    ctx: *mut ProcessImageContext,
    axis_index: u32,
    actual_pos: f64,
    actual_vel: f64,
    status_flags: u32,
) -> bool {
    if ctx.is_null() || (axis_index as usize) >= MAX_AXES {
        return false;
    }
    if let Ok(mut axes) = (*ctx).axes.lock() {
        let slot = &mut axes[axis_index as usize];
        slot.actual_pos = actual_pos;
        slot.actual_vel = actual_vel;
        slot.status_flags = status_flags;
        return true;
    }
    false
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_tick_scan(ctx: *mut ProcessImageContext) -> u64 {
    if ctx.is_null() {
        return 0;
    }
    (*ctx).scan_counter.fetch_add(1, Ordering::AcqRel) + 1
}

#[no_mangle]
pub unsafe extern "C" fn fb_hal_get_scan_count(ctx: *const ProcessImageContext) -> u64 {
    if ctx.is_null() {
        return 0;
    }
    (*ctx).scan_counter.load(Ordering::Acquire)
}
