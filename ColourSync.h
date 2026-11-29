#pragma once

#include "stdafx.h"
#include "Colour.h"

// Lightweight static-colour sources evaluated by the helper while Mode=static.
// Every 2 seconds the helper asks for the current target colour:
//   accent    - Windows accent colour (registry read, ~free)
//   wallpaper - dominant colour of the desktop wallpaper (decoded only when the
//               wallpaper file changes)
//   schedule  - interpolation across user-defined time-of-day points
//               ("HH:MM=RRGGBB;HH:MM=RRGGBB, wraps midnight")
class ColourSync
{
public:
	enum class Source
	{
		None,
		Accent,
		Wallpaper,
		Schedule,
	};

	void Configure(Source source, const std::wstring& schedule);

	// Returns false when no colour is available for the current source.
	bool Compute(Colour& out);

	static Source ParseSource(const std::wstring& name);
	static std::vector<std::pair<int, Colour>> ParseSchedule(const std::wstring& csv);

private:
	Source m_source = Source::None;
	std::vector<std::pair<int, Colour>> m_schedule; // minutes-of-day, colour

	// Wallpaper cache: only re-decodes when the file actually changes.
	std::wstring m_wallpaperPath;
	FILETIME m_wallpaperTime{};
	bool m_wallpaperValid = false;
	Colour m_wallpaperColour{};

	bool ComputeWallpaper(Colour& out);
	static bool DecodeWallpaperDominantColour(const std::wstring& path, Colour& out);
};