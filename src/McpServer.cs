using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace SolidWorksMcp
{
    public class McpServer
    {
        private readonly SolidWorksController _controller;
        private readonly JavaScriptSerializer _json;

        public McpServer(SolidWorksController controller)
        {
            _controller = controller;
            _json = new JavaScriptSerializer
            {
                MaxJsonLength = int.MaxValue
            };
        }

        public void RunStdioLoop()
        {
            Logger.Info("SolidWorks MCP Server started in Stdio mode.");
            Stream inputStream = Console.OpenStandardInput();
            Stream outputStream = Console.OpenStandardOutput();
            StreamReader reader = new StreamReader(inputStream, new UTF8Encoding(false));
            StreamWriter writer = new StreamWriter(outputStream, new UTF8Encoding(false))
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            while (true)
            {
                string line = reader.ReadLine();
                if (line == null)
                {
                    Logger.Info("Stdin EOF reached. Exiting MCP server loop.");
                    break;
                }

                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }

                // Support both newline-delimited JSON (standard MCP stdio) and Content-Length headers
                bool useContentLengthHeader = false;
                if (trimmed.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    useContentLengthHeader = true;
                    int contentLength = int.Parse(trimmed.Substring("Content-Length:".Length).Trim(), CultureInfo.InvariantCulture);
                    // Read until blank line
                    while (!string.IsNullOrEmpty(reader.ReadLine()))
                    {
                    }
                    char[] buf = new char[contentLength];
                    int readTotal = 0;
                    while (readTotal < contentLength)
                    {
                        int n = reader.Read(buf, readTotal, contentLength - readTotal);
                        if (n <= 0) break;
                        readTotal += n;
                    }
                    trimmed = new string(buf, 0, readTotal);
                }

                string responseJson = ProcessJsonRpcMessage(trimmed);
                if (!string.IsNullOrEmpty(responseJson))
                {
                    if (useContentLengthHeader)
                    {
                        int byteCount = Encoding.UTF8.GetByteCount(responseJson);
                        writer.Write("Content-Length: " + byteCount + "\r\n\r\n" + responseJson);
                        writer.Flush();
                    }
                    else
                    {
                        writer.WriteLine(responseJson);
                    }
                }
            }
        }

        public string ProcessJsonRpcMessage(string rawJson)
        {
            object id = null;
            try
            {
                var msg = _json.Deserialize<Dictionary<string, object>>(rawJson);
                if (msg == null)
                {
                    return null;
                }

                bool hasId = msg.TryGetValue("id", out id);
                string method = msg.ContainsKey("method") ? Convert.ToString(msg["method"]) : "";
                var @params = msg.ContainsKey("params") ? msg["params"] as Dictionary<string, object> : null;

                Logger.Info("MCP Request: method=" + method + (hasId ? ", id=" + id : " (notification)"));

                // Notifications (no id) do not receive a JSON-RPC response
                if (!hasId || method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                object resultObj;
                switch (method)
                {
                    case "initialize":
                        string clientProtocol = "2024-11-05";
                        if (@params != null && @params.ContainsKey("protocolVersion"))
                        {
                            clientProtocol = Convert.ToString(@params["protocolVersion"]);
                        }
                        resultObj = new Dictionary<string, object>
                        {
                            { "protocolVersion", clientProtocol },
                            {
                                "capabilities", new Dictionary<string, object>
                                {
                                    { "tools", new Dictionary<string, object> { { "listChanged", false } } }
                                }
                            },
                            {
                                "serverInfo", new Dictionary<string, object>
                                {
                                    { "name", "solidworks-mcp-server" },
                                    { "version", "1.0.0" }
                                }
                            }
                        };
                        break;

                    case "ping":
                        resultObj = new Dictionary<string, object>();
                        break;

                    case "tools/list":
                        resultObj = new Dictionary<string, object>
                        {
                            { "tools", GetToolsDefinition() }
                        };
                        break;

                    case "resources/list":
                        resultObj = new Dictionary<string, object>
                        {
                            { "resources", new object[0] }
                        };
                        break;

                    case "prompts/list":
                        resultObj = new Dictionary<string, object>
                        {
                            { "prompts", new object[0] }
                        };
                        break;

                    case "tools/call":
                        resultObj = HandleToolCall(@params);
                        break;

                    default:
                        return BuildErrorResponse(id, -32601, "Method not found: " + method);
                }

                return BuildSuccessResponse(id, resultObj);
            }
            catch (Exception ex)
            {
                Logger.Error("Error processing JSON-RPC message", ex);
                return BuildErrorResponse(id, -32603, ex.Message);
            }
        }

        public Dictionary<string, object> ExecuteToolDirect(string toolName, Dictionary<string, object> args)
        {
            if (args == null)
            {
                args = new Dictionary<string, object>();
            }

            switch (toolName)
            {
                case "detect_solidworks":
                {
                    bool connectCom = GetBool(args, "connect_com", true);
                    bool startIfNotRunning = GetBool(args, "start_if_not_running", false);
                    bool visible = GetBool(args, "visible", true);
                    return _controller.DetectSolidWorks(connectCom, startIfNotRunning, visible);
                }

                case "get_active_document":
                {
                    return _controller.GetActiveDocument();
                }

                case "create_part_document":
                {
                    string templatePath = GetString(args, "template_path", null);
                    return _controller.CreatePartDocument(templatePath);
                }

                case "create_sketch":
                {
                    string plane = GetString(args, "plane", "Front");
                    string shape = GetString(args, "shape", "rectangle");
                    double widthMm = GetDouble(args, "width_mm", 0.0);
                    double heightMm = GetDouble(args, "height_mm", 0.0);
                    double diameterMm = GetDouble(args, "diameter_mm", 0.0);
                    double centerXMm = GetDouble(args, "center_x_mm", 0.0);
                    double centerYMm = GetDouble(args, "center_y_mm", 0.0);
                    bool addDims = GetBool(args, "add_dimensions", true);
                    return _controller.CreateSketch(plane, shape, widthMm, heightMm, diameterMm, centerXMm, centerYMm, addDims);
                }

                case "extrude_sketch":
                {
                    double depthMm = GetDouble(args, "depth_mm", 0.0);
                    string sketchName = GetString(args, "sketch_name", null);
                    string direction = GetString(args, "direction", "blind");
                    bool reverse = GetBool(args, "reverse_direction", false);
                    bool merge = GetBool(args, "merge", true);
                    double draftDeg = GetDouble(args, "draft_angle_deg", 0.0);
                    return _controller.ExtrudeSketch(depthMm, sketchName, direction, reverse, merge, draftDeg, false);
                }

                case "cut_extrude_sketch":
                {
                    double depthMm = GetDouble(args, "depth_mm", 0.0);
                    string sketchName = GetString(args, "sketch_name", null);
                    string direction = GetString(args, "direction", "blind");
                    bool reverse = GetBool(args, "reverse_direction", false);
                    double draftDeg = GetDouble(args, "draft_angle_deg", 0.0);
                    return _controller.ExtrudeSketch(depthMm, sketchName, direction, reverse, true, draftDeg, true);
                }

                case "revolve_sketch":
                {
                    string sketchName = GetString(args, "sketch_name", null);
                    string axisName = GetString(args, "axis_name", null);
                    double angleDeg = GetDouble(args, "angle_deg", 360.0);
                    bool merge = GetBool(args, "merge", true);
                    return _controller.RevolveSketch(sketchName, axisName, angleDeg, merge);
                }

                case "add_fillet":
                {
                    double radiusMm = GetDouble(args, "radius_mm", 0.0);
                    List<double[]> edgeCoords = GetPoints3DList(args, "edge_coordinates");
                    bool selectAllSharp = GetBool(args, "select_all_sharp_edges", false);
                    return _controller.AddFillet(radiusMm, edgeCoords, selectAllSharp);
                }

                case "create_reference_plane":
                {
                    string basePlane = GetString(args, "base_plane", "Front");
                    double offsetMm = GetDouble(args, "offset_mm", 0.0);
                    double angleDeg = GetDouble(args, "angle_deg", 0.0);
                    string axisName = GetString(args, "axis_name", null);
                    bool flip = GetBool(args, "flip", false);
                    string planeName = GetString(args, "plane_name", null);
                    return _controller.CreateReferencePlane(basePlane, offsetMm, angleDeg, axisName, flip, planeName);
                }

                case "add_chamfer":
                {
                    double distMm = GetDouble(args, "distance_mm", 0.0);
                    double angleDeg = GetDouble(args, "angle_deg", 45.0);
                    List<double[]> edgeCoords = GetPoints3DList(args, "edge_coordinates");
                    bool selectAllSharp = GetBool(args, "select_all_sharp_edges", false);
                    bool flipDir = GetBool(args, "flip_direction", false);
                    return _controller.AddChamfer(distMm, angleDeg, edgeCoords, selectAllSharp, flipDir);
                }

                case "pattern_feature":
                {
                    string patternType = GetString(args, "pattern_type", null);
                    string featureName = GetString(args, "feature_name", null);
                    string dirAxis = GetString(args, "direction_axis", null);
                    double spacingMm = GetDouble(args, "spacing_mm", 0.0);
                    int count = (int)Math.Round(GetDouble(args, "count", 0.0));
                    string axisName = GetString(args, "axis_name", null);
                    double angleDeg = GetDouble(args, "angle_deg", 360.0);
                    bool equalSpacing = GetBool(args, "equal_spacing", true);
                    bool flipDir = GetBool(args, "flip_direction", false);
                    bool geomPattern = GetBool(args, "geometry_pattern", false);
                    return _controller.PatternFeature(patternType, featureName, dirAxis, spacingMm, count, axisName, angleDeg, equalSpacing, flipDir, geomPattern);
                }

                case "loft_sections":
                {
                    List<string> sketchNames = GetStringList(args, "sketch_names");
                    bool merge = GetBool(args, "merge", true);
                    bool closed = GetBool(args, "closed", false);
                    bool keepTangency = GetBool(args, "keep_tangency", true);
                    List<string> guides = GetStringList(args, "guide_curves");
                    return _controller.LoftSections(sketchNames, merge, closed, keepTangency, guides);
                }

                case "sweep_profile":
                {
                    string profileSk = GetString(args, "profile_sketch", null);
                    string pathSk = GetString(args, "path_sketch", null);
                    bool merge = GetBool(args, "merge", true);
                    bool keepTangency = GetBool(args, "keep_tangency", false);
                    double twistDeg = GetDouble(args, "twist_angle_deg", 0.0);
                    return _controller.SweepProfile(profileSk, pathSk, merge, keepTangency, twistDeg);
                }

                case "export_document":
                {
                    string outputPath = GetString(args, "output_path", null);
                    bool overwrite = GetBool(args, "overwrite", false);
                    return _controller.ExportDocument(outputPath, overwrite);
                }

                case "inspect_feature_tree":
                {
                    bool forceRebuild = GetBool(args, "force_rebuild", true);
                    double? expX = GetNullableDouble(args, "expected_width_x_mm");
                    double? expY = GetNullableDouble(args, "expected_height_y_mm");
                    double? expZ = GetNullableDouble(args, "expected_depth_z_mm");
                    double tol = GetDouble(args, "tolerance_mm", 0.05);
                    string docPath = GetString(args, "document_path", GetString(args, "assembly_path", null));
                    return _controller.InspectFeatureTree(forceRebuild, expX, expY, expZ, tol, docPath);
                }

                case "save_document":
                {
                    string filePath = GetString(args, "file_path", null);
                    bool overwrite = GetBool(args, "overwrite", false);
                    return _controller.SaveDocument(filePath, overwrite);
                }

                case "create_hex_bolt":
                {
                    double nomDia = GetDouble(args, "nominal_diameter_mm", 6.0);
                    double pitch = GetDouble(args, "pitch_mm", 1.0);
                    double threadLen = GetDouble(args, "thread_length_mm", 50.0);
                    double totalLen = GetDouble(args, "total_length_mm", 55.0);
                    double headFlats = GetDouble(args, "head_across_flats_mm", 10.0);
                    bool helical = GetBool(args, "include_helical_thread", true);
                    return _controller.CreateHexBolt(nomDia, pitch, threadLen, totalLen, headFlats, helical);
                }

                case "create_polygon_sketch":
                {
                    string plane = GetString(args, "plane", "Front");
                    List<double[]> points = GetPointsList(args, "points");
                    bool closed = GetBool(args, "closed", true);
                    return _controller.CreatePolygonSketch(plane, points, closed);
                }

                case "create_assembly_and_add_components":
                {
                    bool createNew = GetBool(args, "create_new", false);
                    string templatePath = GetString(args, "template_path", null);
                    List<Dictionary<string, object>> components = GetDictionaryList(args, "components");
                    return _controller.CreateAssemblyAndAddComponents(createNew, templatePath, components);
                }

                case "add_assembly_mate":
                {
                    string mateType = GetString(args, "mate_type", "");
                    object entity1 = GetObjectValue(args, "entity_1");
                    object entity2 = GetObjectValue(args, "entity_2");
                    string alignment = GetString(args, "alignment", "closest");
                    bool flip = GetBool(args, "flip", false);
                    double distanceMm = GetDouble(args, "distance_mm", 0.0);
                    double angleDeg = GetDouble(args, "angle_deg", 0.0);
                    bool lockRotation = GetBool(args, "lock_rotation", false);
                    double ratioNum = GetDouble(args, "ratio_num", 1.0);
                    double ratioDen = GetDouble(args, "ratio_den", 1.0);
                    bool replaceExisting = GetBool(args, "replace_existing", false);
                    string mateName = GetString(args, "mate_name", null);
                    string assemblyPath = GetString(args, "assembly_path", null);
                    return _controller.AddAssemblyMate(mateType, entity1, entity2, alignment, flip, distanceMm, angleDeg, lockRotation, ratioNum, ratioDen, replaceExisting, mateName, assemblyPath);
                }

                case "check_assembly_interference":
                {
                    string driveMateName = GetString(args, "drive_mate_name", null);
                    double? angleStepDeg = GetNullableDouble(args, "angle_step_deg");
                    bool treatCoincidence = GetBool(args, "treat_coincidence_as_interference", false);
                    bool ignoreHidden = GetBool(args, "ignore_hidden_bodies", true);
                    string assemblyPath = GetString(args, "assembly_path", null);
                    return _controller.CheckAssemblyInterference(driveMateName, angleStepDeg, treatCoincidence, ignoreHidden, assemblyPath);
                }

                case "animate_mechanism":
                {
                    string driveMateName = GetString(args, "drive_mate_name", null);
                    double totalAngleDeg = GetDouble(args, "total_angle_deg", 1080.0);
                    double stepDeg = GetDouble(args, "step_deg", 5.0);
                    int frameDelayMs = (int)Math.Round(GetDouble(args, "frame_delay_ms", 25.0));
                    string exportFramesDir = GetString(args, "export_frames_dir", null);
                    string assemblyPath = GetString(args, "assembly_path", null);
                    return _controller.AnimateMechanism(driveMateName, totalAngleDeg, stepDeg, frameDelayMs, exportFramesDir, assemblyPath);
                }

                case "set_feature_appearance":
                {
                    List<string> featureNames = GetStringList(args, "feature_names");
                    string targetScope = GetString(args, "target_scope", "features");
                    List<string> bodyNames = GetStringList(args, "body_names");
                    string preset = GetString(args, "preset", null);
                    double[] colorRgb = GetDoubleArray(args, "color_rgb");
                    double? transparency = GetNullableDouble(args, "transparency");
                    double? ambient = GetNullableDouble(args, "ambient");
                    double? diffuse = GetNullableDouble(args, "diffuse");
                    double? specular = GetNullableDouble(args, "specular");
                    double? shininess = GetNullableDouble(args, "shininess");
                    double? emission = GetNullableDouble(args, "emission");
                    bool removeAppearance = GetBool(args, "remove_appearance", false);
                    string docPath = GetString(args, "document_path", null);
                    bool saveAfter = GetBool(args, "save_after", false);
                    return _controller.SetFeatureAppearance(
                        featureNames, targetScope, bodyNames, preset, colorRgb,
                        transparency, ambient, diffuse, specular, shininess, emission,
                        removeAppearance, docPath, saveAfter);
                }

                default:
                    throw new ArgumentException("Bilinmeyen MCP araci (tool): " + toolName);
            }
        }

        private Dictionary<string, object> HandleToolCall(Dictionary<string, object> @params)
        {
            if (@params == null || !@params.ContainsKey("name"))
            {
                throw new ArgumentException("Missing tool 'name' in tools/call request.");
            }

            string toolName = Convert.ToString(@params["name"]);
            var args = @params.ContainsKey("arguments") ? @params["arguments"] as Dictionary<string, object> : new Dictionary<string, object>();

            try
            {
                Dictionary<string, object> toolOutput = ExecuteToolDirect(toolName, args);
                UpdateHudAfterTool(toolName, toolOutput);
                string serialized = _json.Serialize(toolOutput);
                return new Dictionary<string, object>
                {
                    {
                        "content", new object[]
                        {
                            new Dictionary<string, object>
                            {
                                { "type", "text" },
                                { "text", serialized }
                            }
                        }
                    },
                    { "isError", false }
                };
            }
            catch (Exception ex)
            {
                Logger.Error("Tool execution failed for '" + toolName + "'", ex);
                CadHudOverlay.UpdateStatus(
                    "HATA",
                    "İşlem hatası: " + toolName,
                    TruncateForHud(ex.Message, 78),
                    100);
                var errPayload = new Dictionary<string, object>
                {
                    { "success", false },
                    { "tool", toolName },
                    { "error_type", ex.GetType().Name },
                    { "error_message", ex.Message }
                };
                return new Dictionary<string, object>
                {
                    {
                        "content", new object[]
                        {
                            new Dictionary<string, object>
                            {
                                { "type", "text" },
                                { "text", _json.Serialize(errPayload) }
                            }
                        }
                    },
                    { "isError", true }
                };
            }
        }

        private static void UpdateHudAfterTool(string toolName, Dictionary<string, object> output)
        {
            bool hasIssue = false;
            if (output != null)
            {
                if (output.ContainsKey("success") && output["success"] is bool && !(bool)output["success"]) hasIssue = true;
                if (output.ContainsKey("passed") && output["passed"] is bool && !(bool)output["passed"]) hasIssue = true;
                if (output.ContainsKey("rebuild_healthy") && output["rebuild_healthy"] is bool && !(bool)output["rebuild_healthy"]) hasIssue = true;
                if (output.ContainsKey("status") && string.Equals(Convert.ToString(output["status"]), "Sorunlu", StringComparison.OrdinalIgnoreCase)) hasIssue = true;
            }

            if (hasIssue)
            {
                string detail = toolName + " doğrulamada uyarı verdi";
                if (output != null && output.ContainsKey("mate_status_detail"))
                {
                    detail = "Mate durumu: " + Convert.ToString(output["mate_status_detail"]);
                }
                else if (output != null && output.ContainsKey("interfering_pair_count"))
                {
                    detail = "Çakışan çift sayısı: " + Convert.ToString(output["interfering_pair_count"]);
                }
                CadHudOverlay.UpdateStatus("HATA", "Doğrulama uyarısı (" + toolName + ")", TruncateForHud(detail, 78), 100);
                return;
            }

            string doneLabel;
            switch (toolName)
            {
                case "detect_solidworks":
                    doneLabel = "SolidWorks bağlantısı doğrulandı";
                    break;
                case "get_active_document":
                    doneLabel = "Aktif belge okundu: " + GetString(output, "title", "Belge");
                    break;
                case "create_part_document":
                    doneLabel = "Yeni parça açıldı (MMGS)";
                    break;
                case "create_sketch":
                case "create_polygon_sketch":
                    doneLabel = "Eskiz tamamlandı (" + GetString(output, "plane_used", "Front") + ")";
                    break;
                case "extrude_sketch":
                    doneLabel = "Katı ekstrüzyon: " + GetString(output, "requested_depth_mm", "") + " mm";
                    break;
                case "cut_extrude_sketch":
                    doneLabel = "Kesme (Cut-Extrude): " + GetString(output, "requested_depth_mm", "") + " mm";
                    break;
                case "revolve_sketch":
                    doneLabel = "Döndürerek katı: " + GetString(output, "angle_deg", "360") + "°";
                    break;
                case "add_fillet":
                    doneLabel = "Kenar radyüsü: R=" + GetString(output, "radius_mm", "") + " mm";
                    break;
                case "create_reference_plane":
                    doneLabel = "Referans düzlem: " + GetString(output, "plane_name", "Düzlem");
                    break;
                case "add_chamfer":
                    doneLabel = "Kenar pahı: " + GetString(output, "distance_mm", "") + " mm";
                    break;
                case "pattern_feature":
                    doneLabel = "Çoğaltma (" + GetString(output, "count", "0") + "× " + GetString(output, "pattern_type", "") + ")";
                    break;
                case "loft_sections":
                    doneLabel = "Loft tamamlandı: " + GetString(output, "feature_name", "Loft");
                    break;
                case "sweep_profile":
                    doneLabel = "Süpürme tamamlandı: " + GetString(output, "feature_name", "Sweep");
                    break;
                case "export_document":
                    doneLabel = "Dışa aktarıldı (" + GetString(output, "export_format", "") + ")";
                    break;
                case "create_assembly_and_add_components":
                    doneLabel = "Montaja " + GetString(output, "added_component_count", "0") + " bileşen eklendi";
                    break;
                case "add_assembly_mate":
                {
                    string mt = GetString(output, "mate_type", "");
                    if (string.Equals(mt, "gear", StringComparison.OrdinalIgnoreCase))
                    {
                        doneLabel = "Disli mate baglandi (" + GetString(output, "ratio_num", "1") + ":" + GetString(output, "ratio_den", "1") + ")";
                    }
                    else
                    {
                        doneLabel = "Mate baglandi (" + mt + ")";
                    }
                    break;
                }
                case "check_assembly_interference":
                    doneLabel = "Girişim testi: " + GetString(output, "interfering_pair_count", "0") + " çakışma";
                    break;
                case "animate_mechanism":
                    doneLabel = "Animasyon tamamlandı (" + GetString(output, "frames_rendered", "0") + " kare)";
                    break;
                case "inspect_feature_tree":
                    doneLabel = "Unsur ağacı doğrulandı (" + GetString(output, "feature_count", "0") + " unsur)";
                    break;
                case "save_document":
                    doneLabel = "Kaydedildi: " + Path.GetFileName(GetString(output, "saved_path", "model"));
                    break;
                case "create_hex_bolt":
                    doneLabel = "Metrik cıvata modeli tamamlandı";
                    break;
                case "set_feature_appearance":
                    doneLabel = "Görünüm güncellendi (" + GetString(output, "updated_face_count", "0") + " yüz)";
                    break;
                default:
                    doneLabel = toolName + " tamamlandı";
                    break;
            }

            CadHudOverlay.CompleteStep(TruncateForHud(doneLabel, 48), "Hazır — sıradaki komut bekleniyor");
        }

        private static string TruncateForHud(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string clean = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (clean.Length <= maxLen) return clean;
            return clean.Substring(0, Math.Max(0, maxLen - 3)) + "...";
        }

        private List<Dictionary<string, object>> GetToolsDefinition()
        {
            var tools = new List<Dictionary<string, object>>();

            // 1. detect_solidworks
            tools.Add(new Dictionary<string, object>
            {
                { "name", "detect_solidworks" },
                { "description", "Calisan bir SolidWorks oturumunu tespit eder, COM uzerinden baglanir ve istege bagli olarak SolidWorks'u baslatir." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "connect_com", Prop("boolean", "Calisan SolidWorks oturumuna COM API ile baglan (varsayilan: true).") },
                                { "start_if_not_running", Prop("boolean", "SolidWorks acik degilse yeni bir oturum baslat (varsayilan: false).") },
                                { "visible", Prop("boolean", "SolidWorks penceresini gorunur yap (varsayilan: true).") }
                            }
                        }
                    }
                }
            });

            // 2. get_active_document
            tools.Add(new Dictionary<string, object>
            {
                { "name", "get_active_document" },
                { "description", "Aktif SolidWorks belgesinin adini, tipini (Part/Assembly/Drawing), dosya yolunu ve kati govde boyut/hacim ozetini (mm cinsinden) okur." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>() }
                    }
                }
            });

            // 3. create_part_document
            tools.Add(new Dictionary<string, object>
            {
                { "name", "create_part_document" },
                { "description", "SolidWorks'te MMGS (milimetre) birim sisteminde yeni bir Parca (Part) belgesi olusturur." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "template_path", Prop("string", "Istege bagli ozel .prtdot sablon yolu. Bos birakilirsa varsayilan SolidWorks Parca sablonu kullanilir.") }
                            }
                        }
                    }
                }
            });

            // 4. create_sketch
            tools.Add(new Dictionary<string, object>
            {
                { "name", "create_sketch" },
                { "description", "Belirtilen referans duzleminde (Front/Top/Right veya On/Ust/Sag) milimetre (mm) olculeriyle olculendirilmis ve kisitlanmis 2B cizim (rectangle, center_rectangle veya circle) olusturur." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "plane", Prop("string", "Cizim duzlemi: 'Front' (On Duzlem), 'Top' (Ust Duzlem) veya 'Right' (Sag Duzlem). Varsayilan: 'Front'.") },
                                { "shape", Prop("string", "Cizim sekli: 'rectangle' (orijinden baslayan dikdortgen), 'center_rectangle' (merkez dikdortgeni) veya 'circle' (daire).") },
                                { "width_mm", Prop("number", "Dikdortgen genisligi (X, milimetre cinsinden, orn: 50).") },
                                { "height_mm", Prop("number", "Dikdortgen yuksekligi (Y, milimetre cinsinden, orn: 50).") },
                                { "diameter_mm", Prop("number", "Daire capi (milimetre cinsinden, shape='circle' ise zorunlu).") },
                                { "center_x_mm", Prop("number", "Baslangic/merkez X koordinati (mm, varsayilan: 0).") },
                                { "center_y_mm", Prop("number", "Baslangic/merkez Y koordinati (mm, varsayilan: 0).") },
                                { "add_dimensions", Prop("boolean", "Cizime gercek SolidWorks olculeri (Smart Dimension) ekle (varsayilan: true).") }
                            }
                        },
                        { "required", new string[] { "shape" } }
                    }
                }
            });

            // 5. extrude_sketch
            tools.Add(new Dictionary<string, object>
            {
                { "name", "extrude_sketch" },
                { "description", "Aktif veya belirtilen 2B cizimi milimetre (mm) cinsinden verilen derinlikle 3B kati govdeye (Boss-Extrude) donusturur ve olusan kati boyutlarini dogrular." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "depth_mm", Prop("number", "Ekstruzyon derinligi (milimetre cinsinden, orn: 50).") },
                                { "sketch_name", Prop("string", "Ekstruzyon yapilacak cizim adi. Bos birakilirsa en son olusturulan cizim otomatik secilir.") },
                                { "direction", Prop("string", "Sonlandirma kosulu: 'blind' (kor) veya 'midplane' (orta duzlem). Varsayilan: 'blind'.") },
                                { "reverse_direction", Prop("boolean", "Ekstruzyon yonunu ters cevir (varsayilan: false).") },
                                { "merge", Prop("boolean", "Mevcut kati govdelerle birlestir (varsayilan: true).") },
                                { "draft_angle_deg", Prop("number", "Draft acisi (derece cinsinden, varsayilan: 0).") }
                            }
                        },
                        { "required", new string[] { "depth_mm" } }
                    }
                }
            });

            // 6. cut_extrude_sketch
            tools.Add(new Dictionary<string, object>
            {
                { "name", "cut_extrude_sketch" },
                { "description", "Belirtilen veya en son olusturulan 2B cizimi kullanarak kati govdeden milimetre (mm) derinliginde kesme ekstruzyonu (Cut-Extrude) yapar." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "depth_mm", Prop("number", "Kesme derinligi (milimetre cinsinden).") },
                                { "sketch_name", Prop("string", "Kesme yapilacak cizim adi (opsiyonel).") },
                                { "direction", Prop("string", "'blind', 'through_all' veya 'midplane'. Varsayilan: 'blind'.") },
                                { "reverse_direction", Prop("boolean", "Kesme yonunu ters cevir (varsayilan: false).") },
                                { "draft_angle_deg", Prop("number", "Draft acisi (derece, varsayilan: 0).") }
                            }
                        },
                        { "required", new string[] { "depth_mm" } }
                    }
                }
            });

            // 7. inspect_feature_tree
            tools.Add(new Dictionary<string, object>
            {
                { "name", "inspect_feature_tree" },
                { "description", "Aktif belgenin unsur agacini (FeatureManager), alt cizimleri, olculeri, yeniden olusturma (rebuild) hatalarini ve 3B kati govde boyut/hacim dogrulamasini inceler." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "force_rebuild", Prop("boolean", "Denetim oncesi modeli yeniden olustur (ForceRebuild3, varsayilan: true).") },
                                { "expected_width_x_mm", Prop("number", "Dogrulanacak beklenen X boyutu (mm, opsiyonel).") },
                                { "expected_height_y_mm", Prop("number", "Dogrulanacak beklenen Y boyutu (mm, opsiyonel).") },
                                { "expected_depth_z_mm", Prop("number", "Dogrulanacak beklenen Z boyutu (mm, opsiyonel).") },
                                { "tolerance_mm", Prop("number", "Boyut dogrulama toleransi (mm, varsayilan: 0.05).") },
                                { "document_path", Prop("string", "Istege bagli acilacak/etkinlestirilecek .SLDPRT veya .SLDASM dosya yolu (opsiyonel).") }
                            }
                        }
                    }
                }
            });

            // 8. save_document
            tools.Add(new Dictionary<string, object>
            {
                { "name", "save_document" },
                { "description", "Aktif SolidWorks modelini yeni bir dosya olarak kaydeder. Guvenlik geregi mevcut dosyalarin uzerine yazmaz (overwrite=true verilmedikce)." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "file_path", Prop("string", "Kaydedilecek dosya adi veya tam yolu (orn: 'cube_50x50x50.SLDPRT'). Goreceli yollar projenin output/ klasorune kaydedilir.") },
                                { "overwrite", Prop("boolean", "Mevcut bir dosyanin uzerine yazmaya izin ver (varsayilan: false).") }
                            }
                        },
                        { "required", new string[] { "file_path" } }
                    }
                }
            });

            // 9. create_hex_bolt
            tools.Add(new Dictionary<string, object>
            {
                { "name", "create_hex_bolt" },
                { "description", "5 modullu (1: Altigen Bas, 2: Bas Pahi, 3: Silindirik Saft, 4: Uc Pahi, 5: 3B Helisel Vida Disi) metrik altigen basli civata modeli olusturur." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "nominal_diameter_mm", Prop("number", "Anma capi (mm, M6 icin 6.0).") },
                                { "pitch_mm", Prop("number", "Vida dis adimi (mm, M6 standart 1.0).") },
                                { "thread_length_mm", Prop("number", "Disli saft boyu (mm, orn: 50).") },
                                { "total_length_mm", Prop("number", "Toplam civata boyu (mm, orn: 55).") },
                                { "head_across_flats_mm", Prop("number", "Altigen anahtar agzi genisligi (mm, M6 icin 10.0).") },
                                { "include_helical_thread", Prop("boolean", "Gercek 3B helisel dis kesmesi olustur (varsayilan: true).") }
                            }
                        }
                    }
                }
            });

            // 10. create_polygon_sketch
            tools.Add(new Dictionary<string, object>
            {
                { "name", "create_polygon_sketch" },
                { "description", "Spline kullanmadan, analitik dogrular ve %42 teget yaylarla (CreateArc/Create3PointArc) kapali veya acik 2B poligon profili cizer (epitrokoid, rotor, kam, sasi profilleri). Tum boyutlar mm cinsindendir." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "plane", Prop("string", "Hedef referans duzlemi: 'Front', 'Top', 'Right', Turkce adlar veya ozel RefPlane adi (varsayilan: Front).") },
                                {
                                    "points", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "2B kose noktalari dizisi: [[x_mm, y_mm, fillet_radius_mm], ...] (fillet_radius_mm istege bagli, varsayilan 0)." },
                                        {
                                            "items", new Dictionary<string, object>
                                            {
                                                { "type", "array" },
                                                { "items", new Dictionary<string, object> { { "type", "number" } } }
                                            }
                                        }
                                    }
                                },
                                { "closed", Prop("boolean", "Kapali profil olustur (varsayilan: true). Acik egriler icin false verin.") }
                            }
                        },
                        { "required", new string[] { "points" } }
                    }
                }
            });

            // 11. create_assembly_and_add_components
            tools.Add(new Dictionary<string, object>
            {
                { "name", "create_assembly_and_add_components" },
                { "description", "Yeni bir SolidWorks Montaj (.SLDASM) belgesi olusturur veya aktif montaja .SLDPRT/.SLDASM bilesenleri ekler; ilk koordinat (mm), gorunurluk ve seffaflik ayarlarini yapar." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "create_new", Prop("boolean", "Aktif montaj olsa bile yeni bir montaj belgesi olustur (varsayilan: false).") },
                                { "template_path", Prop("string", "Ozel .asmdot montaj sablonu yolu (istege bagli).") },
                                {
                                    "components", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "Montaja eklenecek bilesen listesi." },
                                        {
                                            "items", new Dictionary<string, object>
                                            {
                                                { "type", "object" },
                                                {
                                                    "properties", new Dictionary<string, object>
                                                    {
                                                        { "path", Prop("string", "Parca veya alt montaj dosya yolu (.SLDPRT/.SLDASM).") },
                                                        { "x_mm", Prop("number", "Baslangic X konumu (mm, varsayilan: 0).") },
                                                        { "y_mm", Prop("number", "Baslangic Y konumu (mm, varsayilan: 0).") },
                                                        { "z_mm", Prop("number", "Baslangic Z konumu (mm, varsayilan: 0).") },
                                                        { "visible", Prop("boolean", "Bilesen gorunurlugu (varsayilan: true).") },
                                                        { "transparent", Prop("boolean", "Ic mekanizmalari incelemek icin seffaf yap (varsayilan: false).") },
                                                        { "fixed", Prop("boolean", "Bileseni sabitle (true) veya yuzdur/serbest birak (false).") },
                                                        { "configuration", Prop("string", "Konfigurasyon adi (istege bagli).") }
                                                    }
                                                },
                                                { "required", new string[] { "path" } }
                                            }
                                        }
                                    }
                                }
                            }
                        },
                        { "required", new string[] { "components" } }
                    }
                }
            });

            // 12. add_assembly_mate
            tools.Add(new Dictionary<string, object>
            {
                { "name", "add_assembly_mate" },
                { "description", "Aktif montajda concentric, coincident, distance, angle veya gear iliskisi (AddMate5 / CreateMateData) ekler (CamFollower kesinlikle yasaktir) ve bilesen sinir kutusunu (GetBox) donerek ters donme kontrolu yapar." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "mate_type", Prop("string", "Iliski turu: 'concentric', 'coincident', 'distance', 'angle' veya 'gear' (CamFollower yasaktir).") },
                                { "entity_1", Prop("object", "Birinci secim: string SelectByID ('Front@Part-1') veya nesne {component, select_id|plane|origin|face_type('planar'|'cylinder'), normal:[nx,ny,nz], diameter_mm, axis:[ax,ay,az], point_mm:[x,y,z]}.") },
                                { "entity_2", Prop("object", "Ikinci secim: string SelectByID veya ayni sekilde nesne secici (montaj duzlemi icin component='assembly').") },
                                { "alignment", Prop("string", "Hizalama: 'aligned', 'anti_aligned' veya 'closest' (varsayilan: closest).") },
                                { "flip", Prop("boolean", "Yonu veya gear mate donus yonunu ters cevir (varsayilan: false).") },
                                { "distance_mm", Prop("number", "distance iliskisi icin mesafe (mm, varsayilan: 0).") },
                                { "angle_deg", Prop("number", "angle iliskisi icin aci (derece, varsayilan: 0).") },
                                { "lock_rotation", Prop("boolean", "Concentric iliskisinde donmeyi kilitle (varsayilan: false).") },
                                { "ratio_num", Prop("number", "gear iliskisi icin disli orani payi (orn: 60 veya 2, varsayilan: 1).") },
                                { "ratio_den", Prop("number", "gear iliskisi icin disli orani paydasi (orn: 90 veya 3, varsayilan: 1).") },
                                { "replace_existing", Prop("boolean", "Ayni mate_name varsa oncekini silip yeniden olustur (varsayilan: false).") },
                                { "mate_name", Prop("string", "Aci taramasinda veya yonetimde kullanilmak uzere mate ozelligine verilecek isim (istege bagli).") },
                                { "assembly_path", Prop("string", "Hedef .SLDASM dosya yolu (verilirse once o montaj acilir/etkinlestirilir).") }
                            }
                        },
                        { "required", new string[] { "mate_type", "entity_1", "entity_2" } }
                    }
                }
            });

            // 13. check_assembly_interference
            tools.Add(new Dictionary<string, object>
            {
                { "name", "check_assembly_interference" },
                { "description", "Aktif montajda gercek SolidWorks girisim (cakisma) kontrolu yapar; istege bagli olarak adlandirilmis bir aci iliskisini 0-360 derece adimlarla dondurerek kinematik tarama calistirir." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "drive_mate_name", Prop("string", "360 derece tarama yapilacak aci iliskisinin adi (istege bagli).") },
                                { "angle_step_deg", Prop("number", "Aci tarama adimi (derece, ornek: 30).") },
                                { "treat_coincidence_as_interference", Prop("boolean", "Cakisik yuzeyleri girisim say (varsayilan: false).") },
                                { "ignore_hidden_bodies", Prop("boolean", "Gizli govdeleri yok say (varsayilan: true).") },
                                { "assembly_path", Prop("string", "Hedef .SLDASM dosya yolu (verilirse once o montaj acilir/etkinlestirilir).") }
                            }
                        }
                    }
                }
            });

            // 14. animate_mechanism
            tools.Add(new Dictionary<string, object>
            {
                { "name", "animate_mechanism" },
                { "description", "Aktif montajda adlandirilmis bir aci/hareket iliskisini adim adim guncelleyerek 3B SolidWorks gorunumunde gercek zamanli mekanizma animasyonu oynatir ve istege bagli PNG kareleri disari aktarir." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "drive_mate_name", Prop("string", "Animasyonu surecek adlandirilmis aci iliskisinin adi (orn: 'DriveAngle').") },
                                { "total_angle_deg", Prop("number", "Toplam tarama acisi (derece; 3:1 Wankel tam rotor turu icin varsayilan: 1080, standart krank/disli icin 360).") },
                                { "step_deg", Prop("number", "Kare basina aci adimi (derece, varsayilan: 5).") },
                                { "frame_delay_ms", Prop("number", "Kareler arasi bekleme suresi (milisaniye, varsayilan: 25).") },
                                { "export_frames_dir", Prop("string", "Istege bagli sirali PNG karelerinin kaydedilecegi klasor yolu.") },
                                { "assembly_path", Prop("string", "Hedef .SLDASM dosya yolu (verilirse once o montaj acilir/etkinlestirilir).") }
                            }
                        },
                        { "required", new string[] { "drive_mate_name" } }
                    }
                }
            });

            // 15. set_feature_appearance
            tools.Add(new Dictionary<string, object>
            {
                { "name", "set_feature_appearance" },
                { "description", "Aktif veya belirtilen SolidWorks Parca (.SLDPRT) belgesindeki secili unsurlara (feature_names), kati govdelere (target_scope='bodies') veya tum parcaya (target_scope='part') renk, seffaflik ve hazir malzeme gorunumu (ornegin camlari seffaf yapma) uygular." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                {
                                    "feature_names", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "Gorunum uygulanacak unsur adlari listesi (orn: ['Yükseklik-Ekstrüzyon2', 'Yükseklik-Ekstrüzyon5']). target_scope='features' iken zorunludur." },
                                        { "items", new Dictionary<string, object> { { "type", "string" } } }
                                    }
                                },
                                { "target_scope", Prop("string", "Uygulama kapsami: 'features' (belirtilen unsurlarin yuzleri, varsayilan), 'bodies' (kati govdeler) veya 'part' (tum parca).") },
                                {
                                    "body_names", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "target_scope='bodies' iken istege bagli kati govde adlari filtresi." },
                                        { "items", new Dictionary<string, object> { { "type", "string" } } }
                                    }
                                },
                                { "preset", Prop("string", "Hazir gorunum stili: 'clear_glass' (varsayilan, %78 seffaf cam), 'blue_glass' / 'glass' (%68 seffaf mavi otomotiv cami), 'dark_tint_glass' (%52 seffaf koyu cam), 'metallic_silver', 'matte_charcoal', 'seat_upholstery', 'accent_cyan', 'opaque_reset' veya 'reset'.") },
                                {
                                    "color_rgb", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "Istege bagli RGB renk dizisi [R, G, B] (0.0-1.0 veya 0-255 araliginda)." },
                                        { "items", new Dictionary<string, object> { { "type", "number" } } }
                                    }
                                },
                                { "transparency", Prop("number", "Seffaflik degeri: 0.0 (tam opak) ile 1.0 (tam seffaf) arasi (cam icin 0.65-0.85 onerilir).") },
                                { "ambient", Prop("number", "Ortam isigi yansima katsayisi (0.0-1.0, opsiyonel).") },
                                { "diffuse", Prop("number", "Dagitim (diffuse) katsayisi (0.0-1.0, opsiyonel).") },
                                { "specular", Prop("number", "Parlama (specular) katsayisi (0.0-1.0, opsiyonel).") },
                                { "shininess", Prop("number", "Parlaklik (shininess) katsayisi (0.0-1.0, opsiyonel).") },
                                { "emission", Prop("number", "Isima (emission) katsayisi (0.0-1.0, opsiyonel).") },
                                { "remove_appearance", Prop("boolean", "Secili hedef uzerindeki renk/seffaflik gorunumunu temizle (varsayilan: false).") },
                                { "document_path", Prop("string", "Istege bagli hedef .SLDPRT dosya yolu (verilirse once etkinlestirilir).") },
                                { "save_after", Prop("boolean", "Gorunum uygulandiktan sonra mevcut kaydedilmis .SLDPRT dosyasini kaydet (varsayilan: false).") }
                            }
                        }
                    }
                }
            });

            // 16. revolve_sketch
            tools.Add(new Dictionary<string, object>
            {
                { "name", "revolve_sketch" },
                { "description", "Aktif veya belirtilen 2B cizimi bir eksen veya skec icindeki merkez cizgisi (centerline) etrafinda FeatureRevolve2 ile dondurerek analitik silindirik/donel kati govde olusturur." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "sketch_name", Prop("string", "Dondurulecek cizim adi. Bos birakilirsa en son/aktif cizim otomatik secilir.") },
                                { "axis_name", Prop("string", "Dondurme ekseni adi (RefAxis orn: 'Axis1', cizim ekseni orn: 'Line4@Çizim1'). Bos birakilirsa skec icindeki ilk centerline kullanilir.") },
                                { "angle_deg", Prop("number", "Dondurme acisi (derece, varsayilan: 360.0).") },
                                { "merge", Prop("boolean", "Mevcut kati govdelerle birlestir (varsayilan: true).") }
                            }
                        }
                    }
                }
            });

            // 17. add_fillet
            tools.Add(new Dictionary<string, object>
            {
                { "name", "add_fillet" },
                { "description", "Aktif parcada verilen [x, y, z] (mm) koordinatlarina en yakin B-Rep kenarlarini (IEdge / GetCurveParams3 orta nokta mesafesi) veya tum keskin kenarlari secip FeatureFillet3 ile sabit yaricapli radyus uygular." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "radius_mm", Prop("number", "Uygulanacak radyus yaricapi (milimetre cinsinden, 0'dan buyuk).") },
                                {
                                    "edge_coordinates", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "Kenar orta noktasina en yakin B-Rep kenarini secmek icin [x_mm, y_mm, z_mm] koordinat noktalarinin listesi." },
                                        {
                                            "items", new Dictionary<string, object>
                                            {
                                                { "type", "array" },
                                                { "items", new Dictionary<string, object> { { "type", "number" } } },
                                                { "minItems", 3 },
                                                { "maxItems", 3 }
                                            }
                                        }
                                    }
                                },
                                { "select_all_sharp_edges", Prop("boolean", "Tum keskin (teget olmayan) kati model kenarlarini otomatik sec ve radyus uygula (varsayilan: false).") }
                            }
                        },
                        { "required", new string[] { "radius_mm" } }
                    }
                }
            });

            // 18. create_reference_plane
            tools.Add(new Dictionary<string, object>
            {
                { "name", "create_reference_plane" },
                { "description", "Mevcut bir duzleme paralel ofset (offset_mm) veya bir eksen/kenar etrafinda acili (angle_deg) yeni referans duzlemi (InsertRefPlane) olusturur ve olusan duzlem adini dondurur." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "base_plane", Prop("string", "Temel referans duzlemi (orn: 'Front', 'Top', 'Right' veya ozel duzlem adi, varsayilan: 'Front').") },
                                { "offset_mm", Prop("number", "Paralel ofset mesafesi (milimetre cinsinden, varsayilan: 0).") },
                                { "angle_deg", Prop("number", "Acili duzlem acisi (derece cinsinden, varsayilan: 0; sifirdan farkli ise axis_name verilmelidir).") },
                                { "axis_name", Prop("string", "Acili duzlem icin dondurme ekseni veya kenar adi (orn: 'Axis1', 'Line1@Çizim1').") },
                                { "flip", Prop("boolean", "Ofset veya aci yonunu ters cevir (varsayilan: false).") },
                                { "plane_name", Prop("string", "Olusturulan duzleme atanacak ozel ad (opsiyonel).") }
                            }
                        }
                    }
                }
            });

            // 19. add_chamfer
            tools.Add(new Dictionary<string, object>
            {
                { "name", "add_chamfer" },
                { "description", "Aktif parcada verilen [x, y, z] (mm) koordinatlarina en yakin kenarlara veya tum keskin kenarlara InsertFeatureChamfer ile aci-mesafe pahi kirar." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "distance_mm", Prop("number", "Pah mesafesi/genisligi (milimetre cinsinden, 0'dan buyuk).") },
                                { "angle_deg", Prop("number", "Pah acisi (derece cinsinden, (0, 90) araliginda, varsayilan: 45.0).") },
                                {
                                    "edge_coordinates", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "Kenar orta noktasina en yakin B-Rep kenarini secmek icin [x_mm, y_mm, z_mm] koordinat noktalarinin listesi." },
                                        {
                                            "items", new Dictionary<string, object>
                                            {
                                                { "type", "array" },
                                                { "items", new Dictionary<string, object> { { "type", "number" } } },
                                                { "minItems", 3 },
                                                { "maxItems", 3 }
                                            }
                                        }
                                    }
                                },
                                { "select_all_sharp_edges", Prop("boolean", "Tum keskin kati model kenarlarini sec (varsayilan: false).") },
                                { "flip_direction", Prop("boolean", "Pah yonunu ters cevir (varsayilan: false).") }
                            }
                        },
                        { "required", new string[] { "distance_mm" } }
                    }
                }
            });

            // 20. pattern_feature
            tools.Add(new Dictionary<string, object>
            {
                { "name", "pattern_feature" },
                { "description", "Secilen unsuru (feature_name) dogrusal (FeatureLinearPattern4) veya dairesel (FeatureCircularPattern4) olarak cogaltir." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "pattern_type", Prop("string", "Cogaltma turu: 'linear' (dogrusal) veya 'circular' (dairesel). Bos birakilirsa parametrelerden otomatik cikarilir.") },
                                { "feature_name", Prop("string", "Cogaltilacak hedef unsurun adi (orn: 'Yükseklik-Ekstrüzyon1', 'Kes-Ekstrüzyon1').") },
                                { "direction_axis", Prop("string", "Dogrusal cogaltma yonu (orn: 'X', 'Y', 'Z', 'Front', 'Axis1', 'Line1@Çizim1' veya kenar).") },
                                { "spacing_mm", Prop("number", "Dogrusal cogaltmada ornekler arasi mesafe (mm).") },
                                { "count", Prop("number", "Toplam ornek sayisi (seed dahil, en az 2).") },
                                { "axis_name", Prop("string", "Dairesel cogaltma ekseni (orn: 'Axis1', 'Line1@Çizim1' veya bos birakilirsa ilk silindir/RefAxis).") },
                                { "angle_deg", Prop("number", "Dairesel cogaltma toplam veya adim acisi (derece, varsayilan: 360.0).") },
                                { "equal_spacing", Prop("boolean", "Dairesel cogaltmada esit aralikli dagitim (varsayilan: true).") },
                                { "flip_direction", Prop("boolean", "Cogaltma yonunu ters cevir (varsayilan: false).") },
                                { "geometry_pattern", Prop("boolean", "Geometri cogaltma modu (varsayilan: false; basarisiz olursa otomatik denenir).") }
                            }
                        },
                        { "required", new string[] { "feature_name", "count" } }
                    }
                }
            });

            // 21. loft_sections
            tools.Add(new Dictionary<string, object>
            {
                { "name", "loft_sections" },
                { "description", "Sirali eskiz isimleri listesini (sketch_names) InsertProtrusionBlend2 ile yumusak kati gecis (Loft) govdesine donusturur." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                {
                                    "sketch_names", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "Sirali kesit eskizi adlari listesi (en az 2 eskiz, orn: ['Çizim1', 'Çizim2'])." },
                                        { "items", new Dictionary<string, object> { { "type", "string" } } }
                                    }
                                },
                                { "merge", Prop("boolean", "Mevcut kati govdelerle birlestir (varsayilan: true).") },
                                { "closed", Prop("boolean", "Kapali dongu loft olustur (varsayilan: false).") },
                                { "keep_tangency", Prop("boolean", "Yuzey tegetligini koru (varsayilan: true).") },
                                {
                                    "guide_curves", new Dictionary<string, object>
                                    {
                                        { "type", "array" },
                                        { "description", "Istege bagli kilavuz egrisi eskizi adlari listesi." },
                                        { "items", new Dictionary<string, object> { { "type", "string" } } }
                                    }
                                }
                            }
                        },
                        { "required", new string[] { "sketch_names" } }
                    }
                }
            });

            // 22. sweep_profile
            tools.Add(new Dictionary<string, object>
            {
                { "name", "sweep_profile" },
                { "description", "Kesit eskizini (profile_sketch) yol eskizi (path_sketch) boyunca InsertProtrusionSwept4 ile supurerek 3B kati govde olusturur." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "profile_sketch", Prop("string", "Kapali kesit profili eskizinin adi.") },
                                { "path_sketch", Prop("string", "Supurme yolu eskizinin adi.") },
                                { "merge", Prop("boolean", "Mevcut kati govdelerle birlestir (varsayilan: true).") },
                                { "keep_tangency", Prop("boolean", "Tegetligi koru (varsayilan: false).") },
                                { "twist_angle_deg", Prop("number", "Yol boyunca burulma acisi (derece, varsayilan: 0.0).") }
                            }
                        },
                        { "required", new string[] { "profile_sketch", "path_sketch" } }
                    }
                }
            });

            // 23. export_document
            tools.Add(new Dictionary<string, object>
            {
                { "name", "export_document" },
                { "description", "Aktif SolidWorks belgesini belirtilen tam dosya yoluna (output_path) uzantisina gore (.step, .x_t, .stl) SaveAs3 ile dogrudan disa aktarir." },
                {
                    "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        {
                            "properties", new Dictionary<string, object>
                            {
                                { "output_path", Prop("string", "Disa aktarilacak hedef dosya yolu ve uzantisi (orn: 'C:\\...\\parca.step', '.x_t' veya '.stl').") },
                                { "overwrite", Prop("boolean", "Hedefte ayni adli dosya varsa uzerine yazmaya izin ver (varsayilan: false).") }
                            }
                        },
                        { "required", new string[] { "output_path" } }
                    }
                }
            });

            return tools;
        }

        private static Dictionary<string, object> Prop(string type, string description)
        {
            return new Dictionary<string, object>
            {
                { "type", type },
                { "description", description }
            };
        }

        private string BuildSuccessResponse(object id, object result)
        {
            var resp = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                { "result", result }
            };
            return _json.Serialize(resp);
        }

        private string BuildErrorResponse(object id, int code, string message)
        {
            var resp = new Dictionary<string, object>
            {
                { "jsonrpc", "2.0" },
                { "id", id },
                {
                    "error", new Dictionary<string, object>
                    {
                        { "code", code },
                        { "message", message }
                    }
                }
            };
            return _json.Serialize(resp);
        }

        private static string GetString(Dictionary<string, object> args, string key, string defaultVal)
        {
            if (args != null && args.ContainsKey(key) && args[key] != null)
            {
                return Convert.ToString(args[key]);
            }
            return defaultVal;
        }

        private static bool GetBool(Dictionary<string, object> args, string key, bool defaultVal)
        {
            if (args != null && args.ContainsKey(key) && args[key] != null)
            {
                if (args[key] is bool) return (bool)args[key];
                bool parsed;
                if (bool.TryParse(Convert.ToString(args[key]), out parsed)) return parsed;
            }
            return defaultVal;
        }

        private static double GetDouble(Dictionary<string, object> args, string key, double defaultVal)
        {
            if (args != null && args.ContainsKey(key) && args[key] != null)
            {
                return Convert.ToDouble(args[key], CultureInfo.InvariantCulture);
            }
            return defaultVal;
        }

        private static double? GetNullableDouble(Dictionary<string, object> args, string key)
        {
            if (args != null && args.ContainsKey(key) && args[key] != null)
            {
                return Convert.ToDouble(args[key], CultureInfo.InvariantCulture);
            }
            return null;
        }

        private static object GetObjectValue(Dictionary<string, object> args, string key)
        {
            if (args != null && args.ContainsKey(key))
            {
                return args[key];
            }
            return null;
        }

        private static List<double[]> GetPointsList(Dictionary<string, object> args, string key)
        {
            var result = new List<double[]>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;

            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;

            foreach (object item in outer)
            {
                if (item == null) continue;
                var ptDict = item as Dictionary<string, object>;
                if (ptDict != null)
                {
                    double px = GetDouble(ptDict, "x_mm", GetDouble(ptDict, "x", 0.0));
                    double py = GetDouble(ptDict, "y_mm", GetDouble(ptDict, "y", 0.0));
                    double pr = GetDouble(ptDict, "fillet_radius_mm", GetDouble(ptDict, "r_mm", 0.0));
                    result.Add(new double[] { px, py, pr });
                    continue;
                }

                IEnumerable coords = item as IEnumerable;
                if (coords != null && !(item is string))
                {
                    var vals = new List<double>();
                    foreach (object c in coords)
                    {
                        vals.Add(Convert.ToDouble(c, CultureInfo.InvariantCulture));
                    }
                    if (vals.Count >= 2)
                    {
                        double r = vals.Count >= 3 ? vals[2] : 0.0;
                        result.Add(new double[] { vals[0], vals[1], r });
                    }
                }
            }
            return result;
        }

        private static List<Dictionary<string, object>> GetDictionaryList(Dictionary<string, object> args, string key)
        {
            var result = new List<Dictionary<string, object>>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;

            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;

            foreach (object item in outer)
            {
                var dict = item as Dictionary<string, object>;
                if (dict != null)
                {
                    result.Add(dict);
                }
            }
            return result;
        }

        private static List<string> GetStringList(Dictionary<string, object> args, string key)
        {
            var result = new List<string>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;

            string single = args[key] as string;
            if (single != null)
            {
                if (!string.IsNullOrWhiteSpace(single)) result.Add(single.Trim());
                return result;
            }

            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null) return result;

            foreach (object item in outer)
            {
                if (item == null) continue;
                string s = Convert.ToString(item, CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(s))
                {
                    result.Add(s.Trim());
                }
            }
            return result;
        }

        private static double[] GetDoubleArray(Dictionary<string, object> args, string key)
        {
            if (args == null || !args.ContainsKey(key) || args[key] == null || args[key] is string) return null;

            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null) return null;

            var vals = new List<double>();
            foreach (object item in outer)
            {
                if (item == null) continue;
                vals.Add(Convert.ToDouble(item, CultureInfo.InvariantCulture));
            }
            return vals.Count > 0 ? vals.ToArray() : null;
        }

        private static List<double[]> GetPoints3DList(Dictionary<string, object> args, string key)
        {
            var result = new List<double[]>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;

            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;

            foreach (object item in outer)
            {
                if (item == null) continue;
                var ptDict = item as Dictionary<string, object>;
                if (ptDict != null)
                {
                    double px = GetDouble(ptDict, "x_mm", GetDouble(ptDict, "x", 0.0));
                    double py = GetDouble(ptDict, "y_mm", GetDouble(ptDict, "y", 0.0));
                    double pz = GetDouble(ptDict, "z_mm", GetDouble(ptDict, "z", 0.0));
                    result.Add(new double[] { px, py, pz });
                    continue;
                }

                IEnumerable coords = item as IEnumerable;
                if (coords != null && !(item is string))
                {
                    var vals = new List<double>();
                    foreach (object c in coords)
                    {
                        vals.Add(Convert.ToDouble(c, CultureInfo.InvariantCulture));
                    }
                    if (vals.Count < 3)
                    {
                        throw new ArgumentException("edge_coordinates icindeki her nokta [x, y, z] olarak 3 deger icermelidir.");
                    }
                    result.Add(new double[] { vals[0], vals[1], vals[2] });
                }
            }
            return result;
        }
    }
}
