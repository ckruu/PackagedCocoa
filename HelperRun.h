#pragma once

#include "stdafx.h"

namespace HelperRun
{
	// Background daemon mode: owns the animation loop so effects keep playing
	// without the GUI. Reads %LocalAppData%\ClevoKb\state.ini, applies changes
	// as they appear, re-applies after sleep/resume, exits on Command=exit.
	int Main();
}