// Created by DeviceIoControl

#include "stdafx.h"
#include "MathConstants.h"
#include "AnimationTiming.h"
#include "BreatheAnimation.h"
#include "ColourFactory.h"

constexpr float BASE_STEPS = 250.0f;
constexpr uint32_t FRAME_DURATION_MS = 25;

BreatheAnimation::BreatheAnimation()
{
	this->GeneratePhases(DefaultPalette(), 1.0f);
}

BreatheAnimation::BreatheAnimation(const std::vector<Colour>& palette, float speed)
{
	this->GeneratePhases(palette.empty() ? DefaultPalette() : palette, speed);
}

std::vector<Colour> BreatheAnimation::DefaultPalette()
{
	ColourFactory factory{};

	std::vector<Colour> palette{};
	palette.reserve(3);
	palette.push_back(factory.Create(255, 0, 0));
	palette.push_back(factory.Create(0, 255, 0));
	palette.push_back(factory.Create(0, 0, 255));

	return palette;
}

void BreatheAnimation::AddFrame(const Frame& frame)
{
	m_frames.AddFrame(frame);
}

std::optional<Frame> BreatheAnimation::GetFrame(uint32_t idx)
{
	return m_frames.GetFrame(idx);
}

bool BreatheAnimation::IsSupportedKB(KeyboardType kbType) const
{
	return kbType != KeyboardType::NONE;
}

uint32_t BreatheAnimation::Size() const
{
	return m_frames.Size();
}

void BreatheAnimation::GeneratePhases(const std::vector<Colour>& palette, float speed)
{
	uint32_t steps = 0;
	uint32_t stepTimeMs = 0;
	ComputePhaseTiming(BASE_STEPS, FRAME_DURATION_MS, speed, steps, stepTimeMs);

	for (const auto& targetColour : palette)
	{
		this->GeneratePhase(targetColour, steps, stepTimeMs);
	}
}

void BreatheAnimation::GeneratePhase(const Colour& targetColour, uint32_t steps, uint32_t stepTimeMs)
{
	for (uint32_t i = 0; i < steps; ++i)
	{
		Colour colour{};
		const auto val = (180.0f / steps) * i;

		// Generate a sine wave for a breathing effect over every palette channel.
		for (size_t channel = 0; channel < targetColour.size(); ++channel)
		{
			colour[channel] = targetColour[channel] * std::sin(val * (MATH_PI / 180.0f));
		}

		m_frames.AddFrame(Zone::ALL, colour, stepTimeMs);
	}
}