#include "stdafx.h"
#include "ColourSync.h"

#include <gdiplus.h>
#pragma comment(lib, "gdiplus.lib")

namespace
{
	uint8_t ClampChannel(int value)
	{
		return static_cast<uint8_t>(std::min(255, std::max(0, value)));
	}

	bool ReadRegistryString(const wchar_t* key, const wchar_t* value, std::wstring& out)
	{
		wchar_t buffer[MAX_PATH] = {};
		DWORD size = sizeof(buffer);
		const LSTATUS status = RegGetValueW(HKEY_CURRENT_USER, key, value, RRF_RT_REG_SZ, nullptr, buffer, &size);
		if (status != ERROR_SUCCESS || buffer[0] == L'\0')
		{
			return false;
		}

		out = buffer;
		return true;
	}

	bool ReadRegistryDword(const wchar_t* key, const wchar_t* value, DWORD& out)
	{
		DWORD data = 0;
		DWORD size = sizeof(data);
		const LSTATUS status = RegGetValueW(HKEY_CURRENT_USER, key, value, RRF_RT_REG_DWORD, nullptr, &data, &size);
		if (status != ERROR_SUCCESS)
		{
			return false;
		}

		out = data;
		return true;
	}

	// The accent registry value is stored as ABGR (0xAABBGGRR).
	Colour FromAbgrDword(DWORD abgr)
	{
		const uint8_t r = static_cast<uint8_t>(abgr & 0xFF);
		const uint8_t g = static_cast<uint8_t>((abgr >> 8) & 0xFF);
		const uint8_t b = static_cast<uint8_t>((abgr >> 16) & 0xFF);
		return Colour{ r, g, b };
	}

	int ParseTimeMinutes(const std::wstring& hhmm)
	{
		// "HH:MM" -> minutes-of-day, -1 when invalid.
		const size_t colon = hhmm.find(L':');
		if (colon == std::wstring::npos || hhmm.size() < colon + 2)
		{
			return -1;
		}

		const int hours = _wtoi(hhmm.substr(0, colon).c_str());
		const int minutes = _wtoi(hhmm.substr(colon + 1).c_str());
		if (hours < 0 || hours > 23 || minutes < 0 || minutes > 59)
		{
			return -1;
		}

		return hours * 60 + minutes;
	}
}

void ColourSync::Configure(Source source, const std::wstring& schedule)
{
	m_source = source;
	m_schedule = ParseSchedule(schedule);
}

ColourSync::Source ColourSync::ParseSource(const std::wstring& name)
{
	std::wstring lowered(name);
	std::transform(lowered.begin(), lowered.end(), lowered.begin(), ::towlower);

	if (lowered == L"accent")		return Source::Accent;
	if (lowered == L"wallpaper")	return Source::Wallpaper;
	if (lowered == L"schedule")		return Source::Schedule;

	return Source::None;
}

std::vector<std::pair<int, Colour>> ColourSync::ParseSchedule(const std::wstring& csv)
{
	std::vector<std::pair<int, Colour>> points{};

	size_t start = 0;
	while (start <= csv.size())
	{
		const size_t semi = csv.find(L';', start);
		const std::wstring entry = csv.substr(start,
			semi == std::wstring::npos ? std::wstring::npos : semi - start);

		const size_t eq = entry.find(L'=');
		if (eq != std::wstring::npos)
		{
			const int minutes = ParseTimeMinutes(entry.substr(0, eq));
			const std::wstring hex = entry.substr(eq + 1);

			if (minutes >= 0 && hex.size() == 6)
			{
				wchar_t* end = nullptr;
				const unsigned long raw = std::wcstoul(hex.c_str(), &end, 16);
				if (end == hex.c_str() + hex.size())
				{
					Colour colour{
						static_cast<uint8_t>((raw >> 16) & 0xFF),
						static_cast<uint8_t>((raw >> 8) & 0xFF),
						static_cast<uint8_t>(raw & 0xFF) };
					points.emplace_back(minutes, colour);
				}
			}
		}

		if (semi == std::wstring::npos)
		{
			break;
		}

		start = semi + 1;
	}

	std::sort(points.begin(), points.end(),
		[](const auto& a, const auto& b) { return a.first < b.first; });

	return points;
}

bool ColourSync::Compute(Colour& out)
{
	switch (m_source)
	{
	case Source::Accent:
	{
		DWORD abgr = 0;
		// Explorer\Accent is where Windows 10/11 actually store the value;
		// Themes\Accent is only kept as a fallback for other builds.
		if (ReadRegistryDword(L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Accent", L"AccentColorMenu", abgr) ||
			ReadRegistryDword(L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Accent", L"AccentColorMenu", abgr))
		{
			out = FromAbgrDword(abgr); // stored as 0xAABBGGRR
			return true;
		}
		return false;
	}

	case Source::Wallpaper:
		return ComputeWallpaper(out);

	case Source::Schedule:
	{
		if (m_schedule.empty())
		{
			return false;
		}

		SYSTEMTIME localTime{};
		GetLocalTime(&localTime);
		const int now = localTime.wHour * 60 + localTime.wMinute;

		if (m_schedule.size() == 1)
		{
			out = m_schedule.front().second;
			return true;
		}

		// Interpolate between the two surrounding points; wraps over midnight.
		for (size_t i = 0; i < m_schedule.size(); ++i)
		{
			const auto& current = m_schedule[i];
			const auto& next = m_schedule[(i + 1) % m_schedule.size()];

			int from = current.first;
			int to = next.first;
			if (i + 1 == m_schedule.size())
			{
				to += 24 * 60; // wrap past midnight back to the first point
			}

			int nowSpanned = now;
			if (i + 1 == m_schedule.size() && now < from)
			{
				nowSpanned += 24 * 60;
			}

			if (nowSpanned >= from && nowSpanned <= to)
			{
				const float t = (to == from)
					? 0.0f
					: static_cast<float>(nowSpanned - from) / static_cast<float>(to - from);

				Colour blended{};
				for (size_t channel = 0; channel < 3; ++channel)
				{
					const auto value = current.second[channel] +
						(next.second[channel] - current.second[channel]) * t;
					blended[channel] = ClampChannel(static_cast<int>(std::lround(value)));
				}

				out = blended;
				return true;
			}
		}

		return false;
	}

	default:
		return false;
	}
}

bool ColourSync::ComputeWallpaper(Colour& out)
{
	std::wstring path;
	if (!ReadRegistryString(L"Control Panel\\Desktop", L"Wallpaper", path) || path.empty())
	{
		return false;
	}

	WIN32_FILE_ATTRIBUTE_DATA attributes{};
	if (!GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &attributes))
	{
		return false;
	}

	const bool changed = !m_wallpaperValid ||
		m_wallpaperPath != path ||
		CompareFileTime(&attributes.ftLastWriteTime, &m_wallpaperTime) != 0;

	if (changed)
	{
		if (!DecodeWallpaperDominantColour(path, m_wallpaperColour))
		{
			return false;
		}

		m_wallpaperPath = path;
		m_wallpaperTime = attributes.ftLastWriteTime;
		m_wallpaperValid = true;
	}

	out = m_wallpaperColour;
	return true;
}

// Decodes the wallpaper once per change and derives a dominant colour from a
// tiny downscale (16x16) - cheap enough to run only when the wallpaper changes.
bool ColourSync::DecodeWallpaperDominantColour(const std::wstring& path, Colour& out)
{
	Gdiplus::GdiplusStartupInput gdiplusStartup{};
	ULONG_PTR token = 0;
	if (Gdiplus::GdiplusStartup(&token, &gdiplusStartup, nullptr) != Gdiplus::Ok)
	{
		return false;
	}

	struct GdiplusScope
	{
		ULONG_PTR token;
		~GdiplusScope() { Gdiplus::GdiplusShutdown(token); }
	} scope{ token };

	std::unique_ptr<Gdiplus::Image> image(Gdiplus::Image::FromFile(path.c_str()));
	if (!image || image->GetLastStatus() != Gdiplus::Ok)
	{
		return false;
	}

	const UINT thumbSize = 16;
	std::unique_ptr<Gdiplus::Bitmap> thumbnail(
		static_cast<Gdiplus::Bitmap*>(image->GetThumbnailImage(thumbSize, thumbSize, nullptr, nullptr)));
	if (!thumbnail || thumbnail->GetLastStatus() != Gdiplus::Ok)
	{
		return false;
	}

	struct Bucket
	{
		int weight = 0;
		long long r = 0;
		long long g = 0;
		long long b = 0;
		long long count = 0;
	};

	std::vector<Bucket> buckets(4096);
	long long totalR = 0;
	long long totalG = 0;
	long long totalB = 0;
	long long totalCount = 0;

	for (UINT y = 0; y < thumbSize; ++y)
	{
		for (UINT x = 0; x < thumbSize; ++x)
		{
			Gdiplus::Color pixel{};
			if (thumbnail->GetPixel(x, y, &pixel) != Gdiplus::Ok)
			{
				continue;
			}

			const int r = pixel.GetR();
			const int g = pixel.GetG();
			const int b = pixel.GetB();

			const int colourfulness = std::max({ r, g, b }) - std::min({ r, g, b });
			auto& bucket = buckets[((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4)];
			bucket.weight += 1 + colourfulness;
			bucket.r += r;
			bucket.g += g;
			bucket.b += b;
			bucket.count += 1;

			totalR += r;
			totalG += g;
			totalB += b;
			totalCount += 1;
		}
	}

	if (totalCount == 0)
	{
		return false;
	}

	const Bucket* best = nullptr;
	for (const auto& bucket : buckets)
	{
		if (bucket.count > 0 && (!best || bucket.weight > best->weight))
		{
			best = &bucket;
		}
	}

	if (best && best->weight > static_cast<int>(totalCount) + 8)
	{
		// A colourful bucket stands out; use it, otherwise fall back to the average.
		out = Colour{
			ClampChannel(static_cast<int>(best->r / best->count)),
			ClampChannel(static_cast<int>(best->g / best->count)),
			ClampChannel(static_cast<int>(best->b / best->count)) };
	}
	else
	{
		out = Colour{
			ClampChannel(static_cast<int>(totalR / totalCount)),
			ClampChannel(static_cast<int>(totalG / totalCount)),
			ClampChannel(static_cast<int>(totalB / totalCount)) };
	}

	return true;
}