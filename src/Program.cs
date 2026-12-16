using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;

namespace SolidWorksMcp
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Console.InputEncoding = new UTF8Encoding(false);

            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string workspaceRoot = Path.GetFullPath(Path.Combine(exeDir, ".."));
            if (!Directory.Exists(Path.Combine(workspaceRoot, "src")))
            {
                workspaceRoot = exeDir;
            }

            Logger.Initialize(workspaceRoot);

            var controller = new SolidWorksController(workspaceRoot);
            var server = new McpServer(controller);
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

            try
            {
                if (args != null && args.Length > 0)
                {
                    string mode = args[0].Trim().ToLowerInvariant();

                    if (mode == "--cli" || mode == "cli" || mode == "--cli-file" || mode == "--cli-b64")
                    {
                        if (args.Length < 2)
                        {
                            Console.Error.WriteLine("Usage: SolidWorksMcpServer.exe --cli <tool_name> [json_args] | --cli-file <tool_name> <json_path> | --cli-b64 <tool_name> <base64_json>");
                            return 1;
                        }

                        string toolName = args[1];
                        var toolArgs = new Dictionary<string, object>();

                        if (mode == "--cli-file")
                        {
                            if (args.Length < 3 || string.IsNullOrWhiteSpace(args[2]))
                            {
                                Console.Error.WriteLine("Usage: SolidWorksMcpServer.exe --cli-file <tool_name> <json_file_path>");
                                return 1;
                            }
                            string jsonFile = args[2].Trim();
                            if (!File.Exists(jsonFile))
                            {
                                throw new FileNotFoundException("CLI JSON dosyasi bulunamadi: " + jsonFile);
                            }
                            string rawJson = File.ReadAllText(jsonFile, new UTF8Encoding(false));
                            if (!string.IsNullOrWhiteSpace(rawJson))
                            {
                                toolArgs = serializer.Deserialize<Dictionary<string, object>>(rawJson);
                            }
                        }
                        else if (mode == "--cli-b64")
                        {
                            if (args.Length >= 3 && !string.IsNullOrWhiteSpace(args[2]))
                            {
                                byte[] bytes = Convert.FromBase64String(args[2].Trim());
                                string rawJson = Encoding.UTF8.GetString(bytes);
                                if (!string.IsNullOrWhiteSpace(rawJson))
                                {
                                    toolArgs = serializer.Deserialize<Dictionary<string, object>>(rawJson);
                                }
                            }
                        }
                        else if (args.Length >= 3 && !string.IsNullOrWhiteSpace(args[2]))
                        {
                            if (args.Length > 3)
                            {
                                throw new ArgumentException("PowerShell tirnak ayristirma hatasi: JSON birden fazla argumana bolundu. '--cli-file <tool> <path.json>' veya '--cli-b64 <tool> <b64>' kullanin.");
                            }
                            try
                            {
                                toolArgs = serializer.Deserialize<Dictionary<string, object>>(args[2]);
                            }
                            catch (ArgumentException ex)
                            {
                                throw new ArgumentException(
                                    "Gecersiz JSON argumani (" + ex.Message + "). Windows PowerShell tirnak sıyirmasini onlemek icin '--cli-file' veya '--cli-b64' kullanin.",
                                    ex);
                            }
                        }

                        Dictionary<string, object> res = server.ExecuteToolDirect(toolName, toolArgs);
                        Console.WriteLine(serializer.Serialize(res));
                        return 0;
                    }
                    else if (mode == "--hud-test")
                    {
                        int durationMs = 3000;
                        if (args.Length >= 2)
                        {
                            double secs;
                            if (double.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out secs) && secs > 0.2)
                            {
                                durationMs = (int)Math.Round(secs * 1000.0);
                            }
                        }

                        CadHudOverlay.HideConsoleWindow();
                        CadHudOverlay.Initialize();
                        try
                        {
                            var phase1 = CadHudOverlay.GetDiagnostics();
                            bool p1Ok = phase1.ContainsKey("visible") && !(bool)phase1["visible"]
                                && phase1.ContainsKey("opacity") && Convert.ToDouble(phase1["opacity"], CultureInfo.InvariantCulture) == 0.0;

                            CadHudOverlay.UpdateStatus("DOĞRULANIYOR", "SolidWorks oturumuna bağlanılıyor...", "COM ROT bağlantısı kontrol ediliyor", 15);
                            System.Threading.Thread.Sleep(Math.Max(150, durationMs / 6));
                            CadHudOverlay.UpdateStatus("ÇİZİYOR", "Eskiz (Sketch) oluşturuluyor...", "Ön Düzlem | R=105 mm, e=15 mm", 55);
                            System.Threading.Thread.Sleep(150);

                            var phase2 = CadHudOverlay.GetDiagnostics();
                            bool p2Ok = phase2.ContainsKey("visible") && (bool)phase2["visible"]
                                && phase2.ContainsKey("opacity") && Convert.ToDouble(phase2["opacity"], CultureInfo.InvariantCulture) >= 0.9
                                && phase2.ContainsKey("status") && string.Equals(Convert.ToString(phase2["status"]), "ÇİZİYOR", StringComparison.Ordinal)
                                && phase2.ContainsKey("auto_hide_timer_enabled") && !(bool)phase2["auto_hide_timer_enabled"];

                            CadHudOverlay.CompleteStep("Eskiz: Ön Düzlem (Epitrokoid profili)", "Hazır — otomatik gizleme sayacı başladı");
                            System.Threading.Thread.Sleep(150);

                            var phase3 = CadHudOverlay.GetDiagnostics();
                            bool p3Ok = phase3.ContainsKey("visible") && (bool)phase3["visible"]
                                && phase3.ContainsKey("status") && string.Equals(Convert.ToString(phase3["status"]), "HAZIR", StringComparison.Ordinal)
                                && phase3.ContainsKey("auto_hide_timer_enabled") && (bool)phase3["auto_hide_timer_enabled"];

                            System.Threading.Thread.Sleep(4300);

                            var phase4 = CadHudOverlay.GetDiagnostics();
                            bool p4Ok = phase4.ContainsKey("visible") && !(bool)phase4["visible"]
                                && phase4.ContainsKey("opacity") && Convert.ToDouble(phase4["opacity"], CultureInfo.InvariantCulture) == 0.0
                                && phase4.ContainsKey("auto_hide_timer_enabled") && !(bool)phase4["auto_hide_timer_enabled"];

                            CadHudOverlay.UpdateStatus("HATA", "Manuel kapatma (×) testi", "Hata durumu otomatik olarak HUD'ı açmalı", 100);
                            System.Threading.Thread.Sleep(150);
                            var phase5Before = CadHudOverlay.GetDiagnostics();
                            bool p5ShownOk = phase5Before.ContainsKey("visible") && (bool)phase5Before["visible"]
                                && phase5Before.ContainsKey("status") && string.Equals(Convert.ToString(phase5Before["status"]), "HATA", StringComparison.Ordinal);

                            CadHudOverlay.Dismiss();
                            System.Threading.Thread.Sleep(150);
                            var phase5After = CadHudOverlay.GetDiagnostics();
                            bool p5DismissedOk = phase5After.ContainsKey("visible") && !(bool)phase5After["visible"]
                                && phase5After.ContainsKey("opacity") && Convert.ToDouble(phase5After["opacity"], CultureInfo.InvariantCulture) == 0.0
                                && phase5After.ContainsKey("auto_hide_timer_enabled") && !(bool)phase5After["auto_hide_timer_enabled"];

                            bool allPassed = p1Ok && p2Ok && p3Ok && p4Ok && p5ShownOk && p5DismissedOk;

                            var result = new Dictionary<string, object>();
                            result["all_passed"] = allPassed;
                            result["status"] = allPassed ? "Basarili" : "Basarisiz";
                            result["test_duration_ms"] = durationMs;
                            result["phase_1_startup"] = phase1;
                            result["phase_2_active"] = phase2;
                            result["phase_3_complete_waiting"] = phase3;
                            result["phase_4_after_idle_4s"] = phase4;
                            result["phase_5_before_dismiss"] = phase5Before;
                            result["phase_5_manual_dismiss"] = phase5After;
                            Console.WriteLine(serializer.Serialize(result));
                            return allPassed ? 0 : 1;
                        }
                        finally
                        {
                            CadHudOverlay.Shutdown();
                        }
                    }
                    else if (mode == "--bolt")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : "civata_55cm_solid.SLDPRT";

                        var report = new Dictionary<string, object>();
                        var steps = new List<Dictionary<string, object>>();

                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(fileName);
                            return det;
                        }));

                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        steps.Add(RunStep("3_create_5_module_m6_bolt", () =>
                            controller.CreateHexBolt(6.0, 1.0, 50.0, 55.0, 10.0, true)));

                        steps.Add(RunStep("4_inspect_feature_tree", () =>
                            controller.InspectFeatureTree(true, 55.0, null, null, 0.2)));

                        steps.Add(RunStep("5_save_document", () =>
                            controller.SaveDocument(fileName, true)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"]) allPassed = false;
                        }
                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;
                        Console.WriteLine(serializer.Serialize(report));
                        return allPassed ? 0 : 2;
                    }
                    else if (mode == "--shaker")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : "Protein_Shaker_Govde.SLDPRT";

                        var report = new Dictionary<string, object>();
                        var steps = new List<Dictionary<string, object>>();

                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(fileName);
                            return det;
                        }));

                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        steps.Add(RunStep("3_create_protein_shaker", () =>
                            controller.CreateProteinShaker(88.0, 160.0, 80.0, 22.0, 70.0, 6.0, 4.0, 16.0)));

                        steps.Add(RunStep("4_inspect_feature_tree", () =>
                            controller.InspectFeatureTree(true, 182.0, 88.0, 88.0, 0.5)));

                        steps.Add(RunStep("5_save_document", () =>
                            controller.SaveDocument(fileName, true)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"]) allPassed = false;
                        }
                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;
                        string jsonOut = serializer.Serialize(report);
                        try
                        {
                            File.WriteAllText(Path.Combine(workspaceRoot, "logs", "last-shaker-report.json"), jsonOut, Encoding.UTF8);
                        }
                        catch { }
                        Console.WriteLine(jsonOut);
                        return allPassed ? 0 : 2;
                    }
                    else if (mode == "--nut")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : "M6_Somun.SLDPRT";

                        var report = new Dictionary<string, object>();
                        var steps = new List<Dictionary<string, object>>();

                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(fileName);
                            return det;
                        }));

                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        steps.Add(RunStep("3_create_m6_hex_nut", () =>
                            controller.CreateHexNut(6.0, 1.0, 5.0, 10.0, true)));

                        steps.Add(RunStep("4_inspect_feature_tree", () =>
                            controller.InspectFeatureTree(true, 5.0, 8.6603, 10.0, 0.2)));

                        steps.Add(RunStep("5_save_document", () =>
                            controller.SaveDocument(fileName, true)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"]) allPassed = false;
                        }
                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;
                        string jsonOut = serializer.Serialize(report);
                        try
                        {
                            File.WriteAllText(Path.Combine(workspaceRoot, "logs", "last-nut-report.json"), jsonOut, Encoding.UTF8);
                        }
                        catch { }
                        Console.WriteLine(jsonOut);
                        return allPassed ? 0 : 2;
                    }
                    else if (mode == "--v8")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : "V8_Motor_Blogu_8000cc_60deg.SLDPRT";

                        var report = new Dictionary<string, object>();
                        var steps = new List<Dictionary<string, object>>();

                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(fileName);
                            return det;
                        }));

                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        steps.Add(RunStep("3_create_v8_engine_block", () =>
                            controller.CreateV8EngineBlock(8000.0, 1000.0, 60.0, 108.0)));

                        steps.Add(RunStep("4_inspect_feature_tree", () =>
                            controller.InspectFeatureTree(true, 570.0, 322.85, 378.56, 1.0)));

                        steps.Add(RunStep("5_save_document", () =>
                            controller.SaveDocument(fileName, true)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"]) allPassed = false;
                        }
                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;
                        string jsonOut = serializer.Serialize(report);
                        try
                        {
                            File.WriteAllText(Path.Combine(workspaceRoot, "logs", "last-v8-report.json"), jsonOut, Encoding.UTF8);
                        }
                        catch { }
                        Console.WriteLine(jsonOut);
                        return allPassed ? 0 : 2;
                    }
                    else if (mode == "--geneva")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : "Geneva_Wheel_6Slot.SLDPRT";

                        var report = new Dictionary<string, object>();
                        var steps = new List<Dictionary<string, object>>();

                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(fileName);
                            return det;
                        }));

                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        steps.Add(RunStep("3_create_6slot_geneva_wheel", () =>
                            controller.CreateGenevaWheel(120.0, 12.0, 6, 8.0, 32.0, 25.0, 20.0, 6.0, 22.8, 1.0, 0.5)));

                        steps.Add(RunStep("4_inspect_feature_tree", () =>
                            controller.InspectFeatureTree(true, 12.0, null, null, 0.5)));

                        steps.Add(RunStep("5_save_document", () =>
                            controller.SaveDocument(fileName, true)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"]) allPassed = false;
                        }
                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;
                        string jsonOut = serializer.Serialize(report);
                        try
                        {
                            File.WriteAllText(Path.Combine(workspaceRoot, "logs", "last-geneva-report.json"), jsonOut, Encoding.UTF8);
                        }
                        catch { }
                        Console.WriteLine(jsonOut);
                        return allPassed ? 0 : 2;
                    }
                    else if (mode == "--impeller")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : "Centrifugal_Impeller_5Blade.SLDPRT";

                        var report = new Dictionary<string, object>();
                        var steps = new List<Dictionary<string, object>>();

                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(fileName);
                            return det;
                        }));

                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        steps.Add(RunStep("3_create_5blade_centrifugal_impeller", () =>
                            controller.CreateCentrifugalImpeller()));

                        steps.Add(RunStep("4_inspect_feature_tree", () =>
                            controller.InspectFeatureTree(true, null, null, null, 0.5)));

                        steps.Add(RunStep("5_save_document", () =>
                            controller.SaveDocument(fileName, true)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"]) allPassed = false;
                        }
                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;
                        string jsonOut = serializer.Serialize(report);
                        try
                        {
                            File.WriteAllText(Path.Combine(workspaceRoot, "logs", "last-impeller-report.json"), jsonOut, Encoding.UTF8);
                        }
                        catch { }
                        Console.WriteLine(jsonOut);
                        return allPassed ? 0 : 2;
                    }
                    else if (mode == "--suv")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : "Conceptual_CSegment_SUV_Clay.SLDPRT";

                        var report = new Dictionary<string, object>();
                        var steps = new List<Dictionary<string, object>>();

                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(fileName);
                            return det;
                        }));

                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        steps.Add(RunStep("3_create_conceptual_suv_model", () =>
                            controller.CreateConceptualSuvModel(700)));

                        steps.Add(RunStep("4_inspect_feature_tree", () =>
                            controller.InspectFeatureTree(true, null, null, null, 0.5)));

                        steps.Add(RunStep("5_save_document", () =>
                            controller.SaveDocument(fileName, true)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"]) allPassed = false;
                        }
                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;
                        string jsonOut = serializer.Serialize(report);
                        try
                        {
                            File.WriteAllText(Path.Combine(workspaceRoot, "logs", "last-suv-report.json"), jsonOut, Encoding.UTF8);
                        }
                        catch { }
                        Console.WriteLine(jsonOut);
                        return allPassed ? 0 : 2;
                    }
                    else if (mode == "--open-inspect")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : "2020_seat_ateca_5fp.SLDPRT";
                        var res = controller.OpenAndInspectDocument(fileName);
                        string jsonOut = serializer.Serialize(res);
                        try
                        {
                            File.WriteAllText(Path.Combine(workspaceRoot, "logs", "last-open-inspect.json"), jsonOut, Encoding.UTF8);
                        }
                        catch { }
                        Console.WriteLine(jsonOut);
                        return 0;
                    }
                    else if (mode == "--ateca")
                    {
                        string baseName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? Path.GetFileNameWithoutExtension(args[1])
                            : "2020_SEAT_Ateca_5FP_CAD_1to1";

                        string sldprtName = baseName + ".SLDPRT";
                        string stepName = baseName + ".STEP";
                        string igsName = baseName + ".IGS";

                        var report = new Dictionary<string, object>();
                        var steps = new List<Dictionary<string, object>>();

                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(sldprtName);
                            return det;
                        }));

                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        steps.Add(RunStep("3_create_seat_ateca_5fp_cad", () =>
                            controller.CreateSeatAteca5FpCadModel(400)));

                        steps.Add(RunStep("4_inspect_feature_tree", () =>
                            controller.InspectFeatureTree(true, null, null, null, 0.5)));

                        steps.Add(RunStep("5_save_step_ap214", () =>
                            controller.SaveDocument(stepName, true)));

                        steps.Add(RunStep("6_save_sldprt", () =>
                            controller.SaveDocument(sldprtName, true)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"]) allPassed = false;
                        }
                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;
                        string jsonOut = serializer.Serialize(report);
                        try
                        {
                            File.WriteAllText(Path.Combine(workspaceRoot, "logs", "last-ateca-report.json"), jsonOut, Encoding.UTF8);
                        }
                        catch { }
                        Console.WriteLine(jsonOut);
                        return allPassed ? 0 : 2;
                    }
                    else if (mode == "--acceptance-test")
                    {
                        string fileName = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                            ? args[1]
                            : string.Format("Cube_50x50x50_{0:yyyyMMdd_HHmmss}.SLDPRT", DateTime.Now);

                        var report = new Dictionary<string, object>();
                        report["test_name"] = "SolidWorks 50x50x50 mm Cube End-to-End Acceptance Test";
                        report["timestamp"] = DateTime.Now.ToString("o");

                        var steps = new List<Dictionary<string, object>>();

                        // Step 1: Detect / start SolidWorks
                        steps.Add(RunStep("1_detect_solidworks", () =>
                        {
                            var det = controller.DetectSolidWorks(true, true, true);
                            controller.CloseAllDocumentsAndPrepareOutput(fileName);
                            return det;
                        }));

                        // Step 2: Create new Part document
                        steps.Add(RunStep("2_create_part_document", () =>
                            controller.CreatePartDocument(null)));

                        // Step 3: Read active document
                        steps.Add(RunStep("3_get_active_document", () =>
                            controller.GetActiveDocument()));

                        // Step 4: Create 50x50 mm dimensionally constrained sketch
                        steps.Add(RunStep("4_create_sketch_50x50mm", () =>
                            controller.CreateSketch("Front", "rectangle", 50.0, 50.0, 0.0, 0.0, 0.0, true)));

                        // Step 5: Extrude sketch to 50 mm
                        steps.Add(RunStep("5_extrude_sketch_50mm", () =>
                            controller.ExtrudeSketch(50.0, null, "blind", false, true, 0.0, false)));

                        // Step 6: Inspect feature tree, rebuild errors, and verify 50x50x50 mm dimensions
                        steps.Add(RunStep("6_inspect_feature_tree_and_verify", () =>
                            controller.InspectFeatureTree(true, 50.0, 50.0, 50.0, 0.05)));

                        // Step 7: Save document under new filename
                        steps.Add(RunStep("7_save_document", () =>
                            controller.SaveDocument(fileName, false)));

                        bool allPassed = true;
                        foreach (var s in steps)
                        {
                            if (!(bool)s["passed"])
                            {
                                allPassed = false;
                            }
                        }

                        report["all_steps_passed"] = allPassed;
                        report["steps"] = steps;

                        Console.WriteLine(serializer.Serialize(report));
                        return allPassed ? 0 : 2;
                    }
                }

                // Default mode: Hide console window & launch non-intrusive CAD HUD alongside MCP Stdio JSON-RPC loop
                CadHudOverlay.HideConsoleWindow();
                CadHudOverlay.Initialize();
                try
                {
                    server.RunStdioLoop();
                }
                finally
                {
                    CadHudOverlay.Shutdown();
                }
                return 0;
            }
            catch (Exception ex)
            {
                Logger.Error("Fatal error in Program.Main", ex);
                var fatal = new Dictionary<string, object>
                {
                    { "success", false },
                    { "error_type", ex.GetType().Name },
                    { "error_message", ex.Message }
                };
                Console.WriteLine(serializer.Serialize(fatal));
                return 1;
            }
        }

        private static Dictionary<string, object> RunStep(string stepName, Func<Dictionary<string, object>> action)
        {
            var stepResult = new Dictionary<string, object>();
            stepResult["step"] = stepName;
            try
            {
                Dictionary<string, object> output = action();
                stepResult["passed"] = true;
                stepResult["result"] = output;
            }
            catch (Exception ex)
            {
                Logger.Error("Acceptance test step failed: " + stepName, ex);
                stepResult["passed"] = false;
                stepResult["error"] = ex.Message;
            }
            return stepResult;
        }
    }
}
