// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

#pragma once

#include <algorithm>
#include <cstdint>
#include <vector>

#include "cab/toys/IAnalogAlphaToy.h"
#include "cab/toys/IMatrixToy.h"
#include "cab/toys/IRGBAToy.h"
#include "cab/toys/IToy.h"
#include "cab/toys/IToyUpdatable.h"
#include "cab/toys/virtual/AnalogAlphaToyGroup.h"
#include "cab/toys/virtual/RGBAToyGroup.h"
#include "general/analog/AnalogAlpha.h"
#include "general/color/RGBAColor.h"

// How the port test lights a toy that a port of a LedWiz equivalent names, such as an LED strip, where other ports name a
// controller output: on a layer of its own, which the toy blends over the layers of effects as it blends theirs.
namespace vpe_dof_toys
{

// The layer the test sets. A toy blends its layers from the lowest number up, so this one is on top. Effects take their
// layer from the table config, where layers are numbered in the tens, and the test runs only without a table. It
// leaves room for the offset a toy group adds to a layer when it passes it on to its toys.
constexpr int TestLayer = 1000000;

// What each colour channel of a matrix toy, such as an LED strip, gets for the full test value: a quarter. A whole strip
// at full white draws the most current it can, some 60 mA per LED, which can overload a supply sized for what effects
// light at once; a quarter is still plain to see. The strip's own brightness and fading curve apply on top, as they do
// to effects: an inverted curve, for LEDs that light at low values, sends 191 for it, as it sends 255 for off.
constexpr int MatrixTestLevel = 64;

enum class Kind
{
	None,
	// an LED strip or a group of RGB toys: dim white over the whole matrix
	ColorMatrix,
	// a group of toys with one output each: the value on each
	ValueMatrix,
	// an RGB toy, such as an RGB LED: white
	Color,
	// a toy with one output, such as a lamp, a motor or a shaker: the value
	Value,
};

inline Kind KindOf(DOF::IToy* toy)
{
	if (dynamic_cast<DOF::IMatrixToy<DOF::RGBAColor>*>(toy))
		return Kind::ColorMatrix;
	if (dynamic_cast<DOF::IMatrixToy<DOF::AnalogAlpha>*>(toy))
		return Kind::ValueMatrix;
	if (dynamic_cast<DOF::IRGBAToy*>(toy))
		return Kind::Color;
	if (dynamic_cast<DOF::IAnalogAlphaToy*>(toy))
		return Kind::Value;
	return Kind::None;
}

template <typename Element> void Fill(DOF::IMatrixToy<Element>* matrix, const Element& value)
{
	const int width = matrix->GetWidth();
	const int height = matrix->GetHeight();
	for (int y = 0; y < height; y++)
	{
		for (int x = 0; x < width; x++)
			matrix->SetElement(TestLayer, x, y, value);
	}
}

// Sets the test layer of a colour matrix, such as an LED strip, to colours, three bytes (red, green, blue) for each point
// from the top left along the rows (x = i % width, y = i / width); the points after them are transparent, so no colours
// clears it. Run on DOF's main thread, as Light. Returns false for a toy that is no colour matrix.
inline bool SetPixels(DOF::IToy* toy, const std::vector<uint8_t>& rgb)
{
	auto* matrix = dynamic_cast<DOF::IMatrixToy<DOF::RGBAColor>*>(toy);
	if (!matrix)
		return false;
	const int width = matrix->GetWidth();
	const int height = matrix->GetHeight();
	const int count = static_cast<int>(rgb.size() / 3);
	for (int y = 0; y < height; y++)
	{
		for (int x = 0; x < width; x++)
		{
			const int i = y * width + x;
			matrix->SetElement(TestLayer, x, y, i < count ? DOF::RGBAColor(rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2], 255) : DOF::RGBAColor());
		}
	}
	// as Light: a group passes its layers on when it updates
	if (dynamic_cast<DOF::RGBAToyGroup*>(toy))
	{
		if (auto* group = dynamic_cast<DOF::IToyUpdatable*>(toy))
			group->UpdateToy();
	}
	return true;
}

// Sets the toy's test layer for `value` (0 to 255), or clears it with 0, as KindOf says. Run on DOF's main thread: its
// cabinet update then sends the toy's outputs to the controllers. Returns false for a toy the test can't light.
// A cleared layer stays, transparent: a strip with no layer sends nothing, so it would keep what the test lit.
inline bool Light(DOF::IToy* toy, int value)
{
	const int v = std::clamp(value, 0, 255);
	switch (KindOf(toy))
	{
	case Kind::ColorMatrix:
	{
		const int level = (v * MatrixTestLevel + 127) / 255;
		Fill(dynamic_cast<DOF::IMatrixToy<DOF::RGBAColor>*>(toy), v > 0 ? DOF::RGBAColor(level, level, level, 255) : DOF::RGBAColor());
		break;
	}
	case Kind::ValueMatrix:
		Fill(dynamic_cast<DOF::IMatrixToy<DOF::AnalogAlpha>*>(toy), v > 0 ? DOF::AnalogAlpha(v, 255) : DOF::AnalogAlpha());
		break;
	case Kind::Color:
		dynamic_cast<DOF::IRGBAToy*>(toy)->GetLayers().GetOrCreateLayer(TestLayer, 1)[0] = v > 0 ? DOF::RGBAColor(v, v, v, 255) : DOF::RGBAColor();
		break;
	case Kind::Value:
		dynamic_cast<DOF::IAnalogAlphaToy*>(toy)->GetLayers().GetOrCreateLayer(TestLayer, 1)[0] = v > 0 ? DOF::AnalogAlpha(v, 255) : DOF::AnalogAlpha();
		break;
	default:
		return false;
	}
	// A group passes its layers on to its toys when it updates, which can come after their own update in the cabinet's:
	// passed on now, they send it with this one.
	if (dynamic_cast<DOF::RGBAToyGroup*>(toy) || dynamic_cast<DOF::AnalogAlphaToyGroup*>(toy))
	{
		if (auto* group = dynamic_cast<DOF::IToyUpdatable*>(toy))
			group->UpdateToy();
	}
	return true;
}

}
