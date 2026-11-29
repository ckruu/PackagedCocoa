// Created by DeviceIoControl

#pragma once

#include "Frame.h"
#include "FrameCollection.h"
#include "IAnimation.h"
#include "Colour.h"


class BreatheAnimation
	: public IAnimation
{
public:
	BreatheAnimation();
	BreatheAnimation(const std::vector<Colour>& palette, float speed);

	std::optional<Frame> GetFrame(uint32_t idx) override;

	bool IsSupportedKB(KeyboardType kbType) const override;

	uint32_t Size() const override;

	~BreatheAnimation() override = default;

protected:
	void AddFrame(const Frame& frame) override;

private:
	FrameCollection m_frames;

	void GeneratePhases(const std::vector<Colour>& palette, float speed);
	void GeneratePhase(const Colour& targetColour, uint32_t steps, uint32_t stepTimeMs);
	static std::vector<Colour> DefaultPalette();
};