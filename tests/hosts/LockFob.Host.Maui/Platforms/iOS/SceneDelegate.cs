// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using Foundation;

namespace LockFob.Host.Maui;

/// <summary>Scene delegate named by the UIApplicationSceneManifest in Info.plist (scene lifecycle, iOS and Mac Catalyst 27 SDKs).</summary>
[Register("SceneDelegate")]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "UIKit scene delegate; the conventional MAUI name, referenced from Info.plist.")]
public class SceneDelegate : MauiUISceneDelegate
{
}
