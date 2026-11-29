#include "stdafx.h"
#include "AnimationTiming.h"
#include "PulsatingBlinkAnimation.h"
#include "ColourFactory.h"

//
// Default palette:
// Sky Blue - rgb(135, 206, 235)
// Forest Green - rgb(34, 139, 34)
// Sunset Orange - rgb(255, 69, 0)
// Rose Pink - rgb(255, 102, 204)
//

constexpr uint32_t BASE_BLANK_MS = 1000;
constexpr uint32_t BASE_BLINK_MS = 200;
constexpr uint32_t MIN_BLANK_MS = 150;
constexpr uint32_t MIN_BLINK_MS = 30;

PulsatingBlinkAnimation::PulsatingBlinkAnimation()
{
	this->GeneratePalette(DefaultPalette(), 1.0f);
}

PulsatingBlinkAnimation::PulsatingBlinkAnimation(const std::vector<Colour>& palette, float speed)
{
	this->GeneratePalette(palette.empty() ? DefaultPalette() : palette, speed);
}

std::vector<Colour> PulsatingBlinkAnimation::DefaultPalette()
{
	ColourFactory factory{};

	std::vector<Colour> palette{};
	palette.reserve(4);
	palette.push_back(factory.Create(135, 206, 235));
	palette.push_back(factory.Create(34, 139, 34));
	palette.push_back(factory.Create(255, 69, 0));
	palette.push_back(factory.Create(255, 102, 204));

	return palette;
}

std::optional<Frame> PulsatingBlinkAnimation::GetFrame(uint32_t idx)
{
	return m_frames.GetFrame(idx);
}

bool PulsatingBlinkAnimation::IsSupportedKB(KeyboardType kbType) const
{
	return kbType != KeyboardType::PER_KEY && kbType != KeyboardType::NONE;
}

uint32_t PulsatingBlinkAnimation::Size() const
{
	return m_frames.Size();
}

void PulsatingBlinkAnimation::AddFrame(const Frame& frame)
{
	m_frames.AddFrame(frame);
}

void PulsatingBlinkAnimation::GeneratePalette(const std::vector<Colour>& palette, float speed)
{
	speed = std::max(0.05f, speed);

	const uint32_t blankTimeMs = std::max(MIN_BLANK_MS,
		static_cast<uint32_t>(std::lround(BASE_BLANK_MS / speed)));
	const uint32_t blinkTimeMs = std::max(MIN_BLINK_MS,
		static_cast<uint32_t>(std::lround(BASE_BLINK_MS / speed)));

	for (const auto& targetColour : palette)
	{
		this->GenerateBlink(targetColour, blankTimeMs, blinkTimeMs);
	}
}

void PulsatingBlinkAnimation::GenerateBlink(const Colour& targetColour, uint32_t blankTimeMs, uint32_t blinkTimeMs)
{
	Colour blankColour{};

	Frame blankFrame(Zone::ALL, blankColour, blankTimeMs);
	Frame colourFrame(Zone::ALL, targetColour, blinkTimeMs);

	m_frames.AddFrame(blankFrame);
	m_frames.AddFrame(colourFrame);
	m_frames.AddFrame(blankFrame);
}