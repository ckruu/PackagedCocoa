#pragma once

#include "IAnimation.h"
#include "FrameCollection.h"
#include "Colour.h"

class ColourTransformAnimation
	: public IAnimation
{
public:
	ColourTransformAnimation();
	ColourTransformAnimation(const std::vector<Colour>& palette, float speed);

	std::optional<Frame> GetFrame(uint32_t idx) override;

	bool IsSupportedKB(KeyboardType kbType) const override;

	uint32_t Size() const override;

	~ColourTransformAnimation() override = default;

private:

	void AddFrame(const Frame& frame) override;

	FrameCollection m_frames{};

	void GenerateChain(const std::vector<Colour>& palette, uint32_t steps, uint32_t stepTimeMs);
	static std::vector<Colour> DefaultPalette();
};