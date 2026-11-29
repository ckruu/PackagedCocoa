// Created by DeviceIoControl

#pragma once

#include "Frame.h"
#include "IAnimation.h"
#include "FrameCollection.h"
#include "Colour.h"

class BreatheAnimationNewColours
	: public IAnimation
{
public:
	BreatheAnimationNewColours();
	BreatheAnimationNewColours(const std::vector<Colour>& palette, float speed);

	std::optional<Frame> GetFrame(uint32_t idx) override;

	bool IsSupportedKB(KeyboardType kbType) const override;

	uint32_t Size() const override;

	~BreatheAnimationNewColours() override = default;

private:
	FrameCollection m_frames;

	void AddFrame(const Frame& frame) override;

	void GeneratePalette(const std::vector<Colour>& palette, float speed);
	void GenerateBreathe(const Colour& targetColour, uint32_t steps, uint32_t stepTimeMs);
	static std::vector<Colour> DefaultPalette();
};