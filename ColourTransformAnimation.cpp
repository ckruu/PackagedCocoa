#include "stdafx.h"
#include "AnimationTiming.h"
#include "ColourFactory.h"
#include "ColourTransformAnimation.h"

constexpr float BASE_STEPS = 200.0f;
constexpr uint32_t FRAME_DURATION_MS = 25;

ColourTransformAnimation::ColourTransformAnimation()
{
	this->GenerateChain(DefaultPalette(), 200, FRAME_DURATION_MS);
}

ColourTransformAnimation::ColourTransformAnimation(const std::vector<Colour>& palette, float speed)
{
	uint32_t steps = 0;
	uint32_t stepTimeMs = 0;
	ComputePhaseTiming(BASE_STEPS, FRAME_DURATION_MS, speed, steps, stepTimeMs);

	this->GenerateChain(palette.empty() ? DefaultPalette() : palette, steps, stepTimeMs);
}

std::vector<Colour> ColourTransformAnimation::DefaultPalette()
{
	ColourFactory factory{};

	std::vector<Colour> palette{};
	palette.reserve(3);
	palette.push_back(factory.Create(255, 0, 0));
	palette.push_back(factory.Create(0, 255, 0));
	palette.push_back(factory.Create(0, 0, 255));

	return palette;
}

std::optional<Frame> ColourTransformAnimation::GetFrame(uint32_t idx)
{
	return m_frames.GetFrame(idx);
}

bool ColourTransformAnimation::IsSupportedKB(KeyboardType kbType) const
{
	return kbType != KeyboardType::PER_KEY && kbType != KeyboardType::NONE;
}

uint32_t ColourTransformAnimation::Size() const
{
	return m_frames.Size();
}

void ColourTransformAnimation::AddFrame(const Frame& frame)
{
	return m_frames.AddFrame(frame);
}

// Walks the palette as a continuous chain: colour[0] -> colour[1] -> ... -> colour[0],
// blending linearly between consecutive colours. Each edge contributes `steps` frames
// and ends exactly on its target colour, so the loop closes without a visual jump.
void ColourTransformAnimation::GenerateChain(const std::vector<Colour>& palette, uint32_t steps, uint32_t stepTimeMs)
{
	if (palette.size() < 2)
	{
		// A single colour cannot transform; emit it as a static colour.
		if (!palette.empty())
		{
			m_frames.AddFrame(Zone::ALL, palette.front(), stepTimeMs);
		}
		return;
	}

	const float edgeSteps = static_cast<float>(steps);

	for (size_t edge = 0; edge < palette.size(); ++edge)
	{
		const Colour& startColour = palette[edge];
		const Colour& endColour = palette[(edge + 1) % palette.size()];

		for (uint32_t i = 1; i <= steps; ++i)
		{
			const float t = static_cast<float>(i) / edgeSteps;

			Colour currentColour{};
			for (size_t channel = 0; channel < startColour.size(); ++channel)
			{
				const auto blended = startColour[channel] +
					(endColour[channel] - startColour[channel]) * t;
				currentColour[channel] = static_cast<uint8_t>(std::lround(blended));
			}

			Frame currentFrame(Zone::ALL, currentColour, stepTimeMs);
			m_frames.AddFrame(currentFrame);
		}
	}
}