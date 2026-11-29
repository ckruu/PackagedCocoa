#include "stdafx.h"
#include "MathConstants.h"
#include "AnimationTiming.h"
#include "BreatheAnimationNewColours.h"
#include "ColourFactory.h"

//
// Default palette:
// rgb(255, 255, 0) yellow
// rgb(255, 0, 0) red
// rgb(255, 0, 255) purple
// rgb(0, 255, 0) green
// rgb(255, 255, 255) white
// rgb(0, 0, 255) blue
// rgb(255, 120, 120) rose
//

constexpr float BASE_STEPS = 40.0f;
constexpr uint32_t FRAME_DURATION_MS = 25;

BreatheAnimationNewColours::BreatheAnimationNewColours()
{
	this->GeneratePalette(DefaultPalette(), 1.0f);
}

BreatheAnimationNewColours::BreatheAnimationNewColours(const std::vector<Colour>& palette, float speed)
{
	this->GeneratePalette(palette.empty() ? DefaultPalette() : palette, speed);
}

std::vector<Colour> BreatheAnimationNewColours::DefaultPalette()
{
	ColourFactory factory{};

	std::vector<Colour> palette{};
	palette.reserve(7);
	palette.push_back(factory.Create(255, 255, 0));
	palette.push_back(factory.Create(255, 0, 0));
	palette.push_back(factory.Create(255, 0, 255));
	palette.push_back(factory.Create(0, 255, 0));
	palette.push_back(factory.Create(255, 255, 255));
	palette.push_back(factory.Create(0, 0, 255));
	palette.push_back(factory.Create(255, 120, 120));

	return palette;
}

std::optional<Frame> BreatheAnimationNewColours::GetFrame(uint32_t idx)
{
	return m_frames.GetFrame(idx);
}

bool BreatheAnimationNewColours::IsSupportedKB(KeyboardType kbType) const
{
	return (kbType != KeyboardType::PER_KEY && kbType != KeyboardType::NONE);
}

uint32_t BreatheAnimationNewColours::Size() const
{
	return m_frames.Size();
}

void BreatheAnimationNewColours::AddFrame(const Frame& frame)
{
	m_frames.AddFrame(frame);
}

void BreatheAnimationNewColours::GeneratePalette(const std::vector<Colour>& palette, float speed)
{
	uint32_t steps = 0;
	uint32_t stepTimeMs = 0;
	ComputePhaseTiming(BASE_STEPS, FRAME_DURATION_MS, speed, steps, stepTimeMs);

	for (const auto& targetColour : palette)
	{
		this->GenerateBreathe(targetColour, steps, stepTimeMs);
	}
}

void BreatheAnimationNewColours::GenerateBreathe(const Colour& targetColour, uint32_t steps, uint32_t stepTimeMs)
{
	for (uint32_t i = 0; i < steps; ++i)
	{
		Colour currentColour{};
		const auto channelBrightness = (180.0f / steps) * i;

		for (size_t channel = 0; channel < targetColour.size(); ++channel)
		{
			currentColour[channel] = targetColour[channel] * std::sin(channelBrightness * (MATH_PI / 180.0f));
		}

		Frame frame(Zone::ALL, currentColour, stepTimeMs);

		this->AddFrame(frame);
	}
}