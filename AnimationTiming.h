#pragma once

#include "stdafx.h"

// Minimum EC write interval in milliseconds. The keyboard EC mailbox is polled at
// roughly 40 Hz by the vendor software; going below this floor spams the interface.
constexpr uint32_t KB_MIN_STEP_MS = 15;

// Computes the step count and per-step duration for an animation phase that
// originally took (baseSteps * baseStepMs) milliseconds, scaled by `speed`.
// Phase duration always scales as 1/speed; the per-step duration never drops
// below KB_MIN_STEP_MS, so higher speeds reduce the step count instead.
inline void ComputePhaseTiming(float baseSteps, uint32_t baseStepMs, float speed,
	uint32_t& outSteps, uint32_t& outStepMs)
{
	speed = std::max(0.05f, speed);

	const float totalMs = (baseSteps * baseStepMs) / speed;
	outStepMs = std::max(KB_MIN_STEP_MS, static_cast<uint32_t>(std::lround(baseStepMs / speed)));
	outSteps = std::max(1u, static_cast<uint32_t>(std::ceil(totalMs / outStepMs)));
}
