using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using Valve.VR;

namespace ToraSpeechOverlay;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        int selfTestIdx = Array.FindIndex(args, a => string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase));
        if (selfTestIdx >= 0)
        {
            string? pngDir = selfTestIdx + 1 < args.Length ? args[selfTestIdx + 1] : null;
            return RunSelfTest(pngDir);
        }

        int wsTestIdx = Array.FindIndex(args, a => string.Equals(a, "--ws-self-test", StringComparison.OrdinalIgnoreCase));
        if (wsTestIdx >= 0 && wsTestIdx + 1 < args.Length)
        {
            return RunWebSocketSelfTest(args[wsTestIdx + 1]);
        }

        string? wsUrl = null;
        int wsUrlIdx = Array.FindIndex(args, a => string.Equals(a, "--ws-url", StringComparison.OrdinalIgnoreCase));
        if (wsUrlIdx >= 0 && wsUrlIdx + 1 < args.Length)
        {
            wsUrl = args[wsUrlIdx + 1];
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportFatalException(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                ReportFatalException(ex);
            }
        };

        try
        {
            DisableProcessPowerThrottling();
            ApplicationConfiguration.Initialize();
            Application.Run(new PreviewForm(wsUrl));
            return 0;
        }
        catch (Exception ex)
        {
            ReportFatalException(ex);
            return 1;
        }
    }

    private const int ProcessPowerThrottlingClass = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const uint ProcessPowerThrottlingIgnoreTimerResolution = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        uint processInformationSize);

    private static void DisableProcessPowerThrottling()
    {
        try
        {
            IntPtr hProcess = GetCurrentProcess();
            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = ProcessPowerThrottlingExecutionSpeed | ProcessPowerThrottlingIgnoreTimerResolution,
                StateMask = 0,
            };
            bool ok = SetProcessInformation(
                hProcess,
                ProcessPowerThrottlingClass,
                ref state,
                (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());

            if (!ok)
            {
                // Fallback for Windows 10 builds that predate IGNORE_TIMER_RESOLUTION
                state.ControlMask = ProcessPowerThrottlingExecutionSpeed;
                state.StateMask = 0;
                SetProcessInformation(
                    hProcess,
                    ProcessPowerThrottlingClass,
                    ref state,
                    (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
            }
        }
        catch
        {
            // Best-effort opt-out; ignore if unsupported on host OS
        }
    }

    private static int RunWebSocketSelfTest(string wsUrl)
    {
        var report = new Dictionary<string, object?>();
        try
        {
            var model = new OverlayPanelModel();
            var stateReady = new ManualResetEventSlim(false);
            ToraSpeechRemoteState? receivedState = null;

            using var client = new ToraSpeechBridgeClient(wsUrl);
            client.StateReceived += st =>
            {
                receivedState = st;
                model.ApplyRemoteState(st);
                stateReady.Set();
            };
            client.Start();

            bool gotState = stateReady.Wait(TimeSpan.FromSeconds(5));
            if (!gotState || receivedState == null)
            {
                report["ok"] = false;
                report["error"] = "Timed out waiting for initial state";
                Console.WriteLine(JsonSerializer.Serialize(report));
                return 1;
            }

            // Send commands to Python server
            client.SendRawAsync(new { type = "typing", active = true }).GetAwaiter().GetResult();
            client.SendRawAsync(new { type = "send_text", text = "こんにちはVR", partial = false }).GetAwaiter().GetResult();
            client.SendRawAsync(new { type = "set_speak_audio", enabled = false }).GetAwaiter().GetResult();
            client.SendRawAsync(new { type = "stop" }).GetAwaiter().GetResult();
            client.SendRawAsync(new { type = "typing", active = false }).GetAwaiter().GetResult();

            Thread.Sleep(200);

            report["ok"] = true;
            report["received_presets"] = receivedState.Presets;
            report["speak_audio_from_server"] = receivedState.SpeakAudio;
            report["model_text_limit"] = model.Input.MaxLength;
            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception ex)
        {
            report["ok"] = false;
            report["error"] = ex.ToString();
            Console.Error.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }
    }

    private static void ReportFatalException(Exception ex)
    {
        try
        {
            string logPath = Path.Combine(AppContext.BaseDirectory, "overlay_error.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Ignore logging failures
        }

        try
        {
            MessageBox.Show(
                $"ToraSpeech VR Overlay でエラーが発生しました:\n\n{ex.Message}\n\n詳細は overlay_error.log をご確認ください。",
                "ToraSpeech VR Overlay Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        catch
        {
            // Ignore UI error dialog failures
        }
    }

    private static bool ClickButton(OverlayPanelModel model, string buttonId, PointerSource source = PointerSource.RightLaser)
    {
        var btn = model.Buttons.FirstOrDefault(b => b.Id == buttonId);
        if (btn == null)
        {
            return false;
        }
        float cx = btn.Bounds.X + btn.Bounds.Width / 2f;
        float cy = btn.Bounds.Y + btn.Bounds.Height / 2f;
        model.UpdatePointer(source, true, cx, cy, true);
        return model.UpdatePointer(source, true, cx, cy, false);
    }

    private static int RunSelfTest(string? previewDir)
    {
        var report = new Dictionary<string, object?>();
        try
        {
            var settings = new OverlaySettings();
            var model = new OverlayPanelModel();
            using var renderer = new OverlayPanelRenderer();
            using var wristRenderer = new WristButtonRenderer();

            // 1. PC mouse hover must be cleared when VR laser interacts
            var speakBtn = model.Buttons.First(b => b.Id == "sys_speak_audio");
            model.UpdatePointer(PointerSource.Mouse, true, speakBtn.Bounds.X + 20f, speakBtn.Bounds.Y + 20f, false);
            bool mouseHoveredBeforeVr = model.Pointers[PointerSource.Mouse].Visible && model.IsButtonHovered("sys_speak_audio");
            ClickButton(model, "k_hira_0_0", PointerSource.RightLaser); // あ
            bool mouseClearedByVr = !model.Pointers[PointerSource.Mouse].Visible && !model.IsButtonHovered("sys_speak_audio");
            ClickButton(model, "act_clear", PointerSource.RightLaser);

            // 2. Test isolated top system buttons including drag handle and recenter (no hide button)
            bool recenterEventFired = false;
            model.RecenterRequested += () => recenterEventFired = true;
            bool dragHandleExists = model.Buttons.Any(b => b.Id == "sys_drag_move");
            bool noHideButton = model.Buttons.All(b => b.Id != "sys_hide");
            ClickButton(model, "sys_speak_audio", PointerSource.LeftLaser);
            ClickButton(model, "sys_voice_input", PointerSource.LeftLaser);
            ClickButton(model, "sys_send_osc", PointerSource.LeftLaser);
            ClickButton(model, "sys_stop", PointerSource.LeftLaser);
            ClickButton(model, "sys_recenter", PointerSource.LeftLaser);
            bool systemChecksOk = !model.SpeakAudioEnabled &&
                                  model.VoiceInputEnabled &&
                                  !model.SendOscEnabled &&
                                  model.StopCount == 1 &&
                                  recenterEventFired &&
                                  dragHandleExists &&
                                  noHideButton;
            ClickButton(model, "sys_speak_audio", PointerSource.LeftLaser);
            ClickButton(model, "sys_send_osc", PointerSource.LeftLaser);

            // 3. Test 50-on (left-to-right)
            ClickButton(model, "k_hira_0_1"); // か
            ClickButton(model, "mod_dakuten"); // が
            ClickButton(model, "k_hira_2_3"); // つ
            ClickButton(model, "mod_small"); // っ
            ClickButton(model, "k_hira_0_5"); // は
            ClickButton(model, "mod_handakuten"); // ぱ
            string gojuonResult = model.Input.DisplayText;

            var aKey = model.Buttons.First(b => b.Id == "k_hira_0_0");
            model.UpdatePointer(PointerSource.RightLaser, true, aKey.Bounds.X + 45f, aKey.Bounds.Y + 35f, false);
            bool rendered = renderer.RenderIfDirty(model);
            bool secondRenderSkipped = !renderer.RenderIfDirty(model);
            // Moving laser within the same key must NOT dirty the 1280x780 panel bitmap (dot is a separate 3D overlay)
            model.UpdatePointer(PointerSource.RightLaser, true, aKey.Bounds.X + 52f, aKey.Bounds.Y + 40f, false);
            bool sameKeyMoveSkipped = !model.IsDirty && !renderer.RenderIfDirty(model);

            if (!string.IsNullOrWhiteSpace(previewDir))
            {
                Directory.CreateDirectory(previewDir);
                renderer.Canvas.Save(Path.Combine(previewDir, "hiragana.png"), ImageFormat.Png);
            }

            ClickButton(model, "act_partial_send");
            bool partialSendOk = model.LastSentText == "がっぱ" && model.LastSendWasPartial && model.Input.DisplayText == "がっぱ";
            ClickButton(model, "act_clear");
            bool clearOk = model.Input.DisplayText == string.Empty;

            // 3b. Test unified 50-on hiragana/katakana toggle + Alnum Shift left of 'z'
            ClickButton(model, "mode_gojuon_kana");
            ClickButton(model, "k_kata_0_0"); // ア
            bool gojuonKataToggleOk = model.GojuonKatakanaMode && model.Input.DisplayText == "ア";
            ClickButton(model, "mode_gojuon_kana");
            ClickButton(model, "act_clear");

            ClickButton(model, "tab_alnum");
            var shiftBtn = model.Buttons.FirstOrDefault(b => b.Id == "mode_alnum_shift");
            var zBtn = model.Buttons.FirstOrDefault(b => b.Id == "alnum_3_0");
            bool shiftLeftOfZ = shiftBtn != null &&
                                zBtn != null &&
                                MathF.Abs(shiftBtn.Bounds.Y - zBtn.Bounds.Y) < 1f &&
                                shiftBtn.Bounds.Right < zBtn.Bounds.Left;
            ClickButton(model, "mode_alnum_shift");
            ClickButton(model, "alnum_3_0"); // Z
            bool alnumShiftWorks = shiftLeftOfZ && model.AlnumShiftEnabled && model.Input.DisplayText == "Z";
            ClickButton(model, "mode_alnum_shift");
            ClickButton(model, "act_clear");

            // 4. Test Romaji tab (no 'ん 確定' button, raw pending display)
            ClickButton(model, "tab_romaji");
            bool noDedicatedNCommit = model.Buttons.All(b => b.Id != "rom_n_commit");
            foreach (char c in "KONNNITIHA")
            {
                ClickButton(model, $"rom_{c}");
            }
            string romajiKonnichiwa = model.Input.DisplayText;
            ClickButton(model, "act_send");
            bool sendClearedOk = model.LastSentText == "こんにちは" && !model.LastSendWasPartial && model.Input.DisplayText == string.Empty;

            foreach (char c in "GAKKOUK")
            {
                ClickButton(model, $"rom_{c}");
            }
            string romajiWithPending = model.Input.DisplayText;

            renderer.RenderIfDirty(model);
            if (!string.IsNullOrWhiteSpace(previewDir))
            {
                renderer.Canvas.Save(Path.Combine(previewDir, "romaji.png"), ImageFormat.Png);
            }

            // 5. Wrist mini button render + transform check
            wristRenderer.RenderIfChanged(panelVisible: false, hovered: true, pressed: false);
            if (!string.IsNullOrWhiteSpace(previewDir))
            {
                wristRenderer.Canvas.Save(Path.Combine(previewDir, "wrist_button.png"), ImageFormat.Png);
            }
            var leftWristMat = OpenVrOverlayHost.BuildWristRelativeTransform(settings);
            settings.WristHand = "right";
            var rightWristMat = OpenVrOverlayHost.BuildWristRelativeTransform(settings);
            settings.WristHand = "left";
            settings.ApplyWristPreset("back_wrist");
            var backWristMat = OpenVrOverlayHost.BuildWristRelativeTransform(settings);
            settings.ApplyWristPreset("above_controller");
            var aboveWristMat = OpenVrOverlayHost.BuildWristRelativeTransform(settings);
            // Front normal (+Z column: m2, m6, m10) must face upward (+Y > 0) for back_wrist & above_controller
            bool wristPresetsFaceUp = backWristMat.m6 > 0.8f && aboveWristMat.m6 > 0.35f && aboveWristMat.m10 > 0.5f;
            bool wristMirrorOk = MathF.Abs(leftWristMat.m3 + rightWristMat.m3) < 1e-4f &&
                                 MathF.Abs(leftWristMat.m3) > 0.01f &&
                                 wristPresetsFaceUp;

            // 6. Controller shortcut detector check (Quest Left X double tap, Left X hold, Left Grip+X, Left Y double tap)
            var detector = new ControllerShortcutDetector();
            bool dt1 = detector.Update("left_x_double", new(true, false, false, false, false, false), 1.00);
            detector.Update("left_x_double", new(false, false, false, false, false, false), 1.10);
            bool dt2 = detector.Update("left_x_double", new(true, false, false, false, false, false), 1.25);
            detector.Reset();
            bool hold1 = detector.Update("left_x_hold", new(true, false, false, false, false, false), 2.00);
            bool hold2 = detector.Update("left_x_hold", new(true, false, false, false, false, false), 2.55);
            detector.Reset();
            bool chord = detector.Update("left_grip_x", new(true, false, true, false, false, false), 3.00);
            bool shortcutChecksOk = !dt1 && dt2 && !hold1 && hold2 && chord;

            // 7. Pointer pitch math check
            var identity = new HmdMatrix34_t
            {
                m0 = 1, m1 = 0, m2 = 0, m3 = 0,
                m4 = 0, m5 = 1, m6 = 0, m7 = 0,
                m8 = 0, m9 = 0, m10 = 1, m11 = 0,
            };
            var dir0 = OpenVrOverlayHost.ComputePointerDirection(identity, 0f);
            var dirDown30 = OpenVrOverlayHost.ComputePointerDirection(identity, -30f);
            bool pitchMathOk = MathF.Abs(dir0.Y) < 1e-4f &&
                               MathF.Abs(dir0.Z + 1f) < 1e-4f &&
                               MathF.Abs(dirDown30.Y + 0.5f) < 1e-3f &&
                               dirDown30.Z < -0.86f;

            // 8. Controller-relative beam transform check (origin=(0,0,0), tip=ray*len, orthonormal axes)
            const float testPitch = -35f;
            const float testLen = 1.2f;
            var beamTransform = OpenVrOverlayHost.BuildControllerRelativeBeamTransform(testPitch, testLen);
            var bx = new System.Numerics.Vector3(beamTransform.m0, beamTransform.m4, beamTransform.m8);
            var by = new System.Numerics.Vector3(beamTransform.m1, beamTransform.m5, beamTransform.m9);
            var bz = new System.Numerics.Vector3(beamTransform.m2, beamTransform.m6, beamTransform.m10);
            var bMid = new System.Numerics.Vector3(beamTransform.m3, beamTransform.m7, beamTransform.m11);
            var reconstructedStart = bMid - by * (testLen * 0.5f);
            var reconstructedEnd = bMid + by * (testLen * 0.5f);
            var expectedDir = OpenVrOverlayHost.ComputePointerDirection(identity, testPitch);
            bool beamMathOk = MathF.Abs(bx.Length() - 1f) < 1e-4f &&
                              MathF.Abs(by.Length() - 1f) < 1e-4f &&
                              MathF.Abs(bz.Length() - 1f) < 1e-4f &&
                              System.Numerics.Vector3.Distance(reconstructedStart, System.Numerics.Vector3.Zero) < 1e-4f &&
                              System.Numerics.Vector3.Distance(reconstructedEnd, expectedDir * testLen) < 1e-4f;

            // 8b. Strict 3D quad raycast check (rejects out-of-bounds plane hits & matches beam tip)
            var panelMat = new HmdMatrix34_t
            {
                m0 = 1, m1 = 0, m2 = 0, m3 = 0f,
                m4 = 0, m5 = 1, m6 = 0, m7 = 1.35f,
                m8 = 0, m9 = 0, m10 = 1, m11 = -1.10f,
            };
            bool hitCenter = OpenVrOverlayHost.IntersectRayWithQuad(
                new System.Numerics.Vector3(0f, 1.35f, 0f),
                new System.Numerics.Vector3(0f, 0f, -1f),
                panelMat, 0.88f, 0.53625f, 4.0f,
                out float cDist, out float cu, out float cv);
            bool missOutside = !OpenVrOverlayHost.IntersectRayWithQuad(
                new System.Numerics.Vector3(0.8f, 1.35f, 0f),
                new System.Numerics.Vector3(0f, 0f, -1f),
                panelMat, 0.88f, 0.53625f, 4.0f,
                out _, out _, out _);
            bool hitLeftBottom = OpenVrOverlayHost.IntersectRayWithQuad(
                new System.Numerics.Vector3(0f, 1.35f, 0f),
                System.Numerics.Vector3.Normalize(new System.Numerics.Vector3(-0.22f, -0.134f, -1.10f)),
                panelMat, 0.88f, 0.53625f, 4.0f,
                out _, out float lbu, out float lbv);
            bool quadRaycastOk = hitCenter && MathF.Abs(cDist - 1.10f) < 1e-4f &&
                                 MathF.Abs(cu - 0.5f) < 1e-4f && MathF.Abs(cv - 0.5f) < 1e-4f &&
                                 missOutside &&
                                 hitLeftBottom && lbu < 0.3f && lbv < 0.3f;

            var dotMat = OpenVrOverlayHost.BuildPointerDotTransform(
                panelMat,
                new System.Numerics.Vector3(0.1f, 1.35f, -1.10f),
                0.002f);
            bool dotTransformOk = MathF.Abs(dotMat.m3 - 0.1f) < 1e-5f &&
                                  MathF.Abs(dotMat.m7 - 1.35f) < 1e-5f &&
                                  MathF.Abs(dotMat.m11 - (-1.098f)) < 1e-5f &&
                                  MathF.Abs(dotMat.m10 - 1f) < 1e-5f;

            bool d3d11Ok = false;
            string? d3d11Error = null;
            try
            {
                using var d3dMain = new D3D11TextureBridge(OverlayPanelModel.PanelWidth, OverlayPanelModel.PanelHeight);
                d3dMain.UploadBitmap(renderer.Canvas);
                using var d3dWrist = new D3D11TextureBridge(WristButtonRenderer.Width, WristButtonRenderer.Height);
                d3dWrist.UploadBitmap(wristRenderer.Canvas);
                using var beamRenderer = new LaserBeamRenderer(System.Drawing.Color.FromArgb(56, 189, 248));
                using var d3dBeam = new D3D11TextureBridge(LaserBeamRenderer.Width, LaserBeamRenderer.Height);
                d3dBeam.UploadBitmap(beamRenderer.Canvas);
                using var dotRenderer = new PointerDotRenderer(System.Drawing.Color.FromArgb(56, 189, 248));
                using var d3dDot = new D3D11TextureBridge(PointerDotRenderer.Size, PointerDotRenderer.Size);
                d3dDot.UploadBitmap(dotRenderer.Canvas);
                d3d11Ok = d3dMain.TexturePointer != IntPtr.Zero &&
                          d3dWrist.TexturePointer != IntPtr.Zero &&
                          d3dBeam.TexturePointer != IntPtr.Zero &&
                          d3dDot.TexturePointer != IntPtr.Zero;
            }
            catch (Exception ex)
            {
                d3d11Error = ex.Message;
            }

            // 9. OpenVR native DLL check
            bool openVrDllLoaded = false;
            bool steamVrConnected = false;
            string? openVrNote = null;
            try
            {
                using var host = new OpenVrOverlayHost(model, settings);
                steamVrConnected = host.TryConnect();
                openVrDllLoaded = true;
                openVrNote = steamVrConnected ? "connected" : host.LastError;
            }
            catch (DllNotFoundException ex)
            {
                openVrNote = $"DllNotFoundException: {ex.Message}";
            }
            catch (Exception ex)
            {
                openVrDllLoaded = true;
                openVrNote = ex.Message;
            }

            int vrEventSize = Marshal.SizeOf<VREvent_t>();
            int controllerStateSize = Marshal.SizeOf<VRControllerState_t>();

            bool ok = mouseHoveredBeforeVr &&
                      mouseClearedByVr &&
                      systemChecksOk &&
                      gojuonResult == "がっぱ" &&
                      partialSendOk &&
                      clearOk &&
                      gojuonKataToggleOk &&
                      alnumShiftWorks &&
                      noDedicatedNCommit &&
                      romajiKonnichiwa == "こんにちは" &&
                      sendClearedOk &&
                      romajiWithPending == "がっこうk" &&
                      wristMirrorOk &&
                      shortcutChecksOk &&
                      pitchMathOk &&
                      beamMathOk &&
                      quadRaycastOk &&
                      dotTransformOk &&
                      rendered &&
                      secondRenderSkipped &&
                      sameKeyMoveSkipped &&
                      d3d11Ok &&
                      openVrDllLoaded &&
                      vrEventSize > 0 &&
                      controllerStateSize > 0;

            report["ok"] = ok;
            report["mouse_focus_clear"] = new { mouseHoveredBeforeVr, mouseClearedByVr };
            report["system_checks_ok"] = systemChecksOk;
            report["no_dedicated_n_commit"] = noDedicatedNCommit;
            report["gojuon_result"] = gojuonResult;
            report["gojuon_kata_toggle_ok"] = gojuonKataToggleOk;
            report["alnum_shift_left_of_z_ok"] = alnumShiftWorks;
            report["romaji"] = new { romajiKonnichiwa, sendClearedOk, romajiWithPending };
            report["wrist_mirror_ok"] = wristMirrorOk;
            report["shortcut_checks_ok"] = shortcutChecksOk;
            report["pitch_math_ok"] = pitchMathOk;
            report["beam_math_ok"] = beamMathOk;
            report["quad_raycast_ok"] = quadRaycastOk;
            report["dot_transform_ok"] = dotTransformOk;
            report["dirty_render"] = new { rendered, secondRenderSkipped, sameKeyMoveSkipped };
            report["d3d11"] = new { ok = d3d11Ok, error = d3d11Error };
            report["openvr"] = new { dllLoaded = openVrDllLoaded, steamVrConnected, note = openVrNote };
            report["struct_sizes"] = new { vrEventSize, controllerStateSize };

            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return ok ? 0 : 1;
        }
        catch (Exception ex)
        {
            report["ok"] = false;
            report["error"] = ex.ToString();
            Console.Error.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }
    }
}
