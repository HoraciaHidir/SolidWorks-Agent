using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace SolidWorksMcp
{
    public class McpServer
    {
        private sealed class PendingRpcMessage
        {
            public string Json;
            public bool UseContentLength;
        }

        private readonly SolidWorksController _controller;
        private readonly JavaScriptSerializer _json;
        private readonly object _stateLock = new object();
        private readonly ConcurrentDictionary<string, bool> _cancelledRequestIds = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        private string _activeRequestId;

        public McpServer(SolidWorksController controller)
        {
            _controller = controller;
            _json = new JavaScriptSerializer
            {
                MaxJsonLength = int.MaxValue
            };
        }

        private static string NormalizeIdKey(object id)
        {
            return id == null ? null : Convert.ToString(id, CultureInfo.InvariantCulture);
        }

        private PendingRpcMessage ReadNextRpcMessage(StreamReader reader)
        {
            while (true)
            {
                string line = reader.ReadLine();
                if (line == null)
                {
                    return null;
                }

                string trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }

                bool useContentLengthHeader = false;
                if (trimmed.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    useContentLengthHeader = true;
                    int contentLength = int.Parse(trimmed.Substring("Content-Length:".Length).Trim(), CultureInfo.InvariantCulture);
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

                return new PendingRpcMessage
                {
                    Json = trimmed,
                    UseContentLength = useContentLengthHeader
                };
            }
        }

        private bool TryHandleCancellationNotification(string rawJson)
        {
            if (string.IsNullOrEmpty(rawJson) || rawJson.IndexOf("notifications/cancelled", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }
            try
            {
                var msg = _json.Deserialize<Dictionary<string, object>>(rawJson);
                if (msg == null) return false;
                string method = msg.ContainsKey("method") ? Convert.ToString(msg["method"]) : "";
                if (!string.Equals(method, "notifications/cancelled", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                var @params = msg.ContainsKey("params") ? msg["params"] as Dictionary<string, object> : null;
                string reqIdKey = (@params != null && @params.ContainsKey("requestId")) ? NormalizeIdKey(@params["requestId"]) : null;
                string reason = (@params != null && @params.ContainsKey("reason")) ? Convert.ToString(@params["reason"]) : "";
                Logger.Warn("MCP Cancellation received (requestId=" + (reqIdKey ?? "*") + ", reason=" + reason + ").");

                if (!string.IsNullOrEmpty(reqIdKey))
                {
                    _cancelledRequestIds[reqIdKey] = true;
                }
                lock (_stateLock)
                {
                    if (string.IsNullOrEmpty(reqIdKey) || string.Equals(_activeRequestId, reqIdKey, StringComparison.Ordinal))
                    {
                        _controller.RequestCancel();
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void RunStdioLoop()
        {
            Logger.Info("SolidWorks MCP Server started in Stdio mode (async reader + cancellation enabled).");
            Stream inputStream = Console.OpenStandardInput();
            Stream outputStream = Console.OpenStandardOutput();
            StreamReader reader = new StreamReader(inputStream, new UTF8Encoding(false));
            StreamWriter writer = new StreamWriter(outputStream, new UTF8Encoding(false))
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            var queue = new BlockingCollection<PendingRpcMessage>();
            var readerThread = new Thread(new ThreadStart(delegate
            {
                try
                {
                    while (true)
                    {
                        PendingRpcMessage incoming = ReadNextRpcMessage(reader);
                        if (incoming == null)
                        {
                            Logger.Info("Stdin EOF reached. Exiting MCP server loop.");
                            _controller.RequestCancel();
                            break;
                        }
                        if (TryHandleCancellationNotification(incoming.Json))
                        {
                            continue;
                        }
                        queue.Add(incoming);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("Stdio reader thread failed", ex);
                    _controller.RequestCancel();
                }
                finally
                {
                    try { queue.CompleteAdding(); } catch { }
                }
            }));
            readerThread.IsBackground = true;
            readerThread.Name = "McpStdinReader";
            readerThread.Start();

            foreach (PendingRpcMessage pending in queue.GetConsumingEnumerable())
            {
                string responseJson = ProcessJsonRpcMessage(pending.Json);
                if (!string.IsNullOrEmpty(responseJson))
                {
                    if (pending.UseContentLength)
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
            string idKey = null;
            try
            {
                var msg = _json.Deserialize<Dictionary<string, object>>(rawJson);
                if (msg == null)
                {
                    return null;
                }

                bool hasId = msg.TryGetValue("id", out id);
                idKey = hasId ? NormalizeIdKey(id) : null;
                string method = msg.ContainsKey("method") ? Convert.ToString(msg["method"]) : "";
                var @params = msg.ContainsKey("params") ? msg["params"] as Dictionary<string, object> : null;

                string toolDetail = "";
                if (string.Equals(method, "tools/call", StringComparison.OrdinalIgnoreCase) && @params != null && @params.ContainsKey("name"))
                {
                    toolDetail = " (" + Convert.ToString(@params["name"]) + ")";
                }
                Logger.Info("MCP Request: method=" + method + toolDetail + (hasId ? ", id=" + idKey : " (notification)"));

                // Notifications (no id) do not receive a JSON-RPC response
                if (!hasId || method.StartsWith("notifications/", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                bool preCancelled;
                if (!string.IsNullOrEmpty(idKey) && _cancelledRequestIds.TryRemove(idKey, out preCancelled) && preCancelled)
                {
                    Logger.Warn("Skipping pre-cancelled queued MCP request id=" + idKey + toolDetail);
                    return BuildErrorResponse(id, -32800, "Request cancelled by client.");
                }

                lock (_stateLock)
                {
                    _activeRequestId = idKey;
                    _controller.ResetCancel();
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
                                    { "version", "1.0.1" }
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
            finally
            {
                lock (_stateLock)
                {
                    _activeRequestId = null;
                    _controller.ResetCancel();
                }
                if (!string.IsNullOrEmpty(idKey))
                {
                    bool dummy;
                    _cancelledRequestIds.TryRemove(idKey, out dummy);
                }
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
                    string featName = GetString(args, "feature_name", null);
                    string targetBodyScope = GetString(args, "target_body_scope", null);
                    return _controller.ExtrudeSketch(depthMm, sketchName, direction, reverse, merge, draftDeg, false, featName, targetBodyScope);
                }

                case "cut_extrude_sketch":
                {
                    double depthMm = GetDouble(args, "depth_mm", 0.0);
                    string sketchName = GetString(args, "sketch_name", null);
                    string direction = GetString(args, "direction", "blind");
                    bool reverse = GetBool(args, "reverse_direction", false);
                    double draftDeg = GetDouble(args, "draft_angle_deg", 0.0);
                    string featName = GetString(args, "feature_name", null);
                    return _controller.ExtrudeSketch(depthMm, sketchName, direction, reverse, true, draftDeg, true, featName);
                }

                case "revolve_sketch":
                {
                    string sketchName = GetString(args, "sketch_name", null);
                    string axisName = GetString(args, "axis_name", null);
                    double angleDeg = GetDouble(args, "angle_deg", 360.0);
                    bool merge = GetBool(args, "merge", true);
                    string featName = GetString(args, "feature_name", null);
                    return _controller.RevolveSketch(sketchName, axisName, angleDeg, merge, featName);
                }

                case "add_fillet":
                {
                    double radiusMm = GetDouble(args, "radius_mm", 0.0);
                    List<double[]> edgeCoords = GetPoints3DList(args, "edge_coordinates");
                    bool selectAllSharp = GetBool(args, "select_all_sharp_edges", false);
                    string featName = GetString(args, "feature_name", null);
                    return _controller.AddFillet(radiusMm, edgeCoords, selectAllSharp, featName);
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
                    string featName = GetString(args, "feature_name", null);
                    return _controller.LoftSections(sketchNames, merge, closed, keepTangency, guides, featName);
                }

                case "sweep_profile":
                {
                    string profileSk = GetString(args, "profile_sketch", null);
                    string pathSk = GetString(args, "path_sketch", null);
                    bool merge = GetBool(args, "merge", true);
                    bool keepTangency = GetBool(args, "keep_tangency", false);
                    double twistDeg = GetDouble(args, "twist_angle_deg", 0.0);
                    string featName = GetString(args, "feature_name", null);
                    return _controller.SweepProfile(profileSk, pathSk, merge, keepTangency, twistDeg, featName);
                }

                case "export_document":
                {
                    string outputPath = GetString(args, "output_path", null);
                    bool overwrite = GetBool(args, "overwrite", false);
                    return _controller.ExportDocument(outputPath, overwrite);
                }

                case "inspect_feature_tree":
                {
                    bool forceRebuild = GetBool(args, "force_rebuild", false);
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

                case "create_world_polygon_sketch":
                {
                    string plane = GetString(args, "plane", "Front");
                    List<double[]> pts3D = GetPoints4DList(args, "points");
                    bool closed = GetBool(args, "closed", true);
                    string sketchName = GetString(args, "sketch_name", null);
                    double[] circleCenter = GetDoubleArray(args, "circle_center_mm");
                    double circleDia = GetDouble(args, "circle_diameter_mm", 0.0);
                    double[] clStart = GetDoubleArray(args, "centerline_start_mm");
                    double[] clEnd = GetDoubleArray(args, "centerline_end_mm");
                    double[] ellCenter = GetDoubleArray(args, "ellipse_center_mm");
                    double[] ellMajor = GetDoubleArray(args, "ellipse_major_point_mm");
                    double[] ellMinor = GetDoubleArray(args, "ellipse_minor_point_mm");
                    List<double[]> lines3D = GetLines3DList(args, "lines");
                    List<double[]> arcs3D = GetArcs3DList(args, "arcs");
                    List<List<double[]>> polygons3D = GetPolygons4DList(args, "polygons");
                    return _controller.CreateWorldPolygonSketch(
                        plane, pts3D, closed, sketchName, circleCenter, circleDia, clStart, clEnd,
                        ellCenter, ellMajor, ellMinor, lines3D, arcs3D, polygons3D);
                }

                case "create_3d_line_sketch":
                {
                    double[] startMm = GetDoubleArray(args, "start_mm");
                    double[] endMm = GetDoubleArray(args, "end_mm");
                    bool construction = GetBool(args, "construction", false);
                    string sketchName = GetString(args, "sketch_name", null);
                    return _controller.Create3DLineSketch(startMm, endMm, construction, sketchName);
                }

                case "create_plane_from_points":
                {
                    double[] originMm = GetDoubleArray(args, "origin_mm");
                    double[] targetMm = GetDoubleArray(args, "normal_target_mm");
                    double[] normalDir = GetDoubleArray(args, "normal_dir");
                    string planeName = GetString(args, "plane_name", null);
                    return _controller.CreatePlaneFromPoints(originMm, targetMm, normalDir, planeName);
                }

                case "mirror_features":
                {
                    string mirrorPlane = GetString(args, "mirror_plane", "Right");
                    List<string> featureNames = GetStringList(args, "feature_names");
                    List<string> bodyNames = GetStringList(args, "body_names");
                    bool geomPat = GetBool(args, "geometry_pattern", false);
                    bool merge = GetBool(args, "merge", true);
                    string featName = GetString(args, "feature_name", null);
                    return _controller.MirrorFeatures(mirrorPlane, featureNames, bodyNames, geomPat, merge, featName);
                }

                case "rename_feature":
                {
                    string currentName = GetString(args, "current_name", null);
                    string newName = GetString(args, "new_name", null);
                    return _controller.RenameFeature(currentName, newName);
                }

                case "delete_feature":
                {
                    List<string> featNames = GetStringList(args, "feature_names");
                    string singleFeat = GetString(args, "feature_name", null);
                    if (featNames.Count == 0 && !string.IsNullOrWhiteSpace(singleFeat)) featNames.Add(singleFeat.Trim());
                    bool delAbsorbed = GetBool(args, "delete_absorbed", true);
                    bool delChildren = GetBool(args, "delete_children", false);
                    return _controller.DeleteFeatures(featNames, delAbsorbed, delChildren);
                }

                case "list_bodies":
                {
                    return _controller.ListBodies();
                }

                case "combine_bodies":
                {
                    string op = GetString(args, "operation", "subtract");
                    string mainBody = GetString(args, "main_body", null);
                    List<string> toolBodies = GetStringList(args, "tool_bodies");
                    string featName = GetString(args, "feature_name", null);
                    return _controller.CombineBodies(op, mainBody, toolBodies, featName);
                }

                case "fillet_edges_safe":
                {
                    double radiusMm = GetDouble(args, "radius_mm", 0.0);
                    List<double[]> edgeCoords = GetPoints3DList(args, "edge_coordinates");
                    bool selectAllSharp = GetBool(args, "select_all_sharp_edges", false);
                    double[] minXyz = GetDoubleArray(args, "min_xyz_mm");
                    double[] maxXyz = GetDoubleArray(args, "max_xyz_mm");
                    double minAng = GetDouble(args, "min_angle_deg", 0.0);
                    double maxAng = GetDouble(args, "max_angle_deg", 180.0);
                    double minLen = GetDouble(args, "min_edge_length_mm", 0.0);
                    List<double> fbRadii = GetDoubleList(args, "fallback_radii_mm");
                    bool perEdgeFb = GetBool(args, "per_edge_fallback", true);
                    double maxSecs = GetDouble(args, "max_seconds", 45.0);
                    return _controller.FilletEdgesSafe(radiusMm, edgeCoords, selectAllSharp, minXyz, maxXyz, minAng, maxAng, minLen, fbRadii, perEdgeFb, maxSecs);
                }

                case "inspect_cfd_geometry":
                {
                    double minEdge = GetDouble(args, "min_edge_threshold_mm", 5.0);
                    double minArea = GetDouble(args, "min_face_area_threshold_mm2", 25.0);
                    double acuteAng = GetDouble(args, "acute_angle_threshold_deg", 45.0);
                    bool forceRebuild = GetBool(args, "force_rebuild", false);
                    bool includeCheck3 = GetBool(args, "include_check3", true);
                    bool includeDihedral = GetBool(args, "include_dihedral_angles", true);
                    int maxItems = (int)Math.Round(GetDouble(args, "max_items", 200.0));
                    bool includePlanarAndSplit = GetBool(args, "include_planar_and_split_faces", false);
                    return _controller.InspectCfdGeometry(minEdge, minArea, acuteAng, forceRebuild, includeCheck3, includeDihedral, maxItems, includePlanarAndSplit);
                }

                case "capture_views":
                {
                    string outDir = GetString(args, "output_dir", null);
                    string prefix = GetString(args, "prefix", "view");
                    List<string> views = GetStringList(args, "views");
                    int w = (int)Math.Round(GetDouble(args, "width", 1400.0));
                    int h = (int)Math.Round(GetDouble(args, "height", 950.0));
                    return _controller.CaptureViews(outDir, prefix, views, w, h);
                }

                case "hide_ref_geometry":
                {
                    return _controller.HideReferenceGeometry();
                }

                case "inspect_faces":
                {
                    double minArea = GetDouble(args, "min_area_mm2", 0.0);
                    string surfFilter = GetString(args, "surface_type", null);
                    string featFilter = GetString(args, "feature_name_contains", null);
                    double[] normFilter = GetDoubleArray(args, "normal_filter");
                    double minDot = GetDouble(args, "min_normal_dot", 0.5);
                    double[] bMin = GetDoubleArray(args, "bbox_min_mm");
                    double[] bMax = GetDoubleArray(args, "bbox_max_mm");
                    bool incSamples = GetBool(args, "include_samples", false);
                    bool incTess = GetBool(args, "include_tess", false);
                    return _controller.InspectFaces(minArea, surfFilter, featFilter, normFilter, minDot, bMin, bMax, incSamples, incTess);
                }

                case "split_line_project":
                {
                    string skName = GetString(args, "sketch_name", null);
                    List<double[]> facePts = GetPoints3DList(args, "face_points_mm");
                    List<int> faceIdxs = GetIntList(args, "face_indices");
                    bool singleDir = GetBool(args, "single_direction", true);
                    bool? flipDir = GetNullableBool(args, "flip_direction");
                    string featName = GetString(args, "feature_name", null);
                    double maxDist = GetDouble(args, "max_face_dist_mm", 15.0);
                    return _controller.SplitLineProject(skName, facePts, faceIdxs, singleDir, flipDir, featName, maxDist);
                }

                case "inspect_shell_profile":
                {
                    int faceIdx = (int)Math.Round(GetDouble(args, "face_index", 0.0));
                    double binSize = GetDouble(args, "bin_size_mm", 100.0);
                    string bodyName = GetString(args, "body_name", null);
                    string axis = GetString(args, "axis", "x");
                    double? bandMin = GetNullableDouble(args, "band_min_mm");
                    double? bandMax = GetNullableDouble(args, "band_max_mm");
                    double crestOff = GetDouble(args, "crest_offset_mm", 25.0);
                    string loftFeat = GetString(args, "loft_feature_name", null);
                    return _controller.InspectShellProfile(faceIdx, binSize, bodyName, axis, bandMin, bandMax, crestOff, loftFeat);
                }

                case "inspect_sketch":
                {
                    string skName = GetString(args, "sketch_name", null);
                    return _controller.InspectSketch(skName);
                }

                case "replace_sketch_polygon":
                {
                    string skName = GetString(args, "sketch_name", null);
                    List<double[]> pts3D = GetPoints4DList(args, "points");
                    bool closed = GetBool(args, "closed", true);
                    return _controller.ReplaceSketchPolygon(skName, pts3D, closed);
                }

                case "thicken_face_to_solid_body":
                {
                    double? fIdxD = GetNullableDouble(args, "face_index");
                    int? fIdx = fIdxD.HasValue ? (int?)Math.Round(fIdxD.Value) : null;
                    double[] fPt = GetDoubleArray(args, "face_point_mm");
                    string featFilter = GetString(args, "feature_name_filter", null);
                    double thickMm = GetDouble(args, "thickness_mm", 5.0);
                    string bName = GetString(args, "body_name", null);
                    string offName = GetString(args, "offset_feature_name", null);
                    int srcIdx = (int)Math.Round(GetDouble(args, "source_body_index", 0.0));
                    double maxDist = GetDouble(args, "max_face_dist_mm", 20.0);
                    return _controller.ThickenFaceToSolidBody(fIdx, fPt, featFilter, thickMm, bName, offName, srcIdx, maxDist);
                }

                case "check_part_body_interference":
                {
                    string mainName = GetString(args, "main_body_name", null);
                    return _controller.CheckPartBodyInterference(mainName);
                }

                case "audit_cad_model":
                {
                    string stepPath = GetString(args, "step_file_path", null);
                    bool incCheck3 = GetBool(args, "include_check3", true);
                    bool incMesh = GetBool(args, "include_mesh_enemies", true);
                    List<string> splitFeats = GetStringList(args, "split_feature_names");
                    string primaryName = GetString(args, "primary_body_name", null);
                    List<string> contactNames = GetStringList(args, "contact_body_names");
                    double bboxTol = GetDouble(args, "bbox_tolerance_mm", 0.05);
                    return _controller.AuditCadModel(stepPath, incCheck3, incMesh, splitFeats, primaryName, contactNames, bboxTol);
                }

                case "extrude_face_convert_entities":
                {
                    string featFilter = GetString(args, "feature_name_filter", null);
                    double[] fPt = GetDoubleArray(args, "face_point_mm");
                    double maxArea = GetDouble(args, "max_face_area_mm2", 15000.0);
                    double depthMm = GetDouble(args, "depth_mm", 10.0);
                    string bodyScope = GetString(args, "target_body_scope", "largest");
                    string skName = GetString(args, "sketch_name", null);
                    string fName = GetString(args, "feature_name", null);
                    bool ensurePos = GetBool(args, "ensure_positive_volume_delta", true);
                    return _controller.ExtrudeFaceConvertEntities(featFilter, fPt, maxArea, depthMm, bodyScope, skName, fName, ensurePos);
                }

                case "delete_face_patch":
                {
                    List<int> fIdxs = GetIntList(args, "face_indices");
                    string featFilter = GetString(args, "feature_name_filter", null);
                    string bodyScope = GetString(args, "target_body_scope", "largest");
                    int opt = (int)Math.Round(GetDouble(args, "option", 1.0));
                    string newName = GetString(args, "feature_name", null);
                    return _controller.DeleteFacePatch(fIdxs, featFilter, bodyScope, opt, newName);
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
            Stopwatch sw = Stopwatch.StartNew();
            Logger.Info("MCP Tool start: " + toolName);

            try
            {
                Dictionary<string, object> toolOutput = ExecuteToolDirect(toolName, args);
                UpdateHudAfterTool(toolName, toolOutput);
                string serialized = _json.Serialize(toolOutput);
                Logger.Info("MCP Tool finished: " + toolName + " (" + sw.ElapsedMilliseconds + " ms, chars=" + serialized.Length + ")");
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
                Logger.Error("Tool execution failed for '" + toolName + "' after " + sw.ElapsedMilliseconds + " ms", ex);
                CadHudOverlay.UpdateStatus(
                    "HATA",
                    "İşlem hatası: " + toolName,
                    TruncateForHud(ex.Message, 78),
                    100);
                var errPayload = new Dictionary<string, object>
                {
                    { "success", false },
                    { "tool", toolName },
                    { "elapsed_ms", sw.ElapsedMilliseconds },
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
                case "create_world_polygon_sketch":
                    doneLabel = "3B dünya eskizi tamamlandı: " + GetString(output, "sketch_name", "");
                    break;
                case "create_3d_line_sketch":
                    doneLabel = "3B çizgi eskizi: " + GetString(output, "sketch_name", "");
                    break;
                case "create_plane_from_points":
                    doneLabel = "Nokta referans düzlemi: " + GetString(output, "plane_name", "");
                    break;
                case "mirror_features":
                    doneLabel = "Aynalama tamamlandı: " + GetString(output, "feature_name", "");
                    break;
                case "rename_feature":
                    doneLabel = "Unsur yeniden adlandırıldı: " + GetString(output, "new_name", "");
                    break;
                case "delete_feature":
                    doneLabel = "Unsurlar silindi (" + GetString(output, "deleted_count", "0") + " adet)";
                    break;
                case "list_bodies":
                    doneLabel = "Gövdeler listelendi (" + GetString(output, "solid_body_count", "0") + " katı)";
                    break;
                case "combine_bodies":
                    doneLabel = "Boolean (" + GetString(output, "operation", "") + ") tamamlandı";
                    break;
                case "fillet_edges_safe":
                    doneLabel = "Güvenli radyus: " + GetString(output, "succeeded_count", "0") + "/" + GetString(output, "matched_count", "0") + " kenar";
                    break;
                case "inspect_cfd_geometry":
                    doneLabel = "CFD B-Rep denetimi (" + GetString(output, "total_faults", "0") + " Check3 hatası)";
                    break;
                case "capture_views":
                    doneLabel = "Görünümler kaydedildi (" + GetString(output, "captured_count", "0") + " PNG)";
                    break;
                case "hide_ref_geometry":
                    doneLabel = "Referans düzlem ve eskizler gizlendi";
                    break;
                case "inspect_faces":
                    doneLabel = "Yüzey analizi: " + GetString(output, "matched_face_count", "0") + " yüzey";
                    break;
                case "split_line_project":
                    doneLabel = "Split Line projeksiyonu: " + GetString(output, "feature_name", "");
                    break;
                case "inspect_shell_profile":
                    doneLabel = "Kesit profili (" + GetString(output, "axis", "x").ToUpperInvariant() + " ekseni)";
                    break;
                case "inspect_sketch":
                    doneLabel = "Eskiz segmentleri okundu: " + GetString(output, "sketch_name", "");
                    break;
                case "replace_sketch_polygon":
                    doneLabel = "Eskiz poligonu güncellendi: " + GetString(output, "sketch_name", "");
                    break;
                case "thicken_face_to_solid_body":
                    doneLabel = "Kalınlaştırma gövdesi: " + GetString(output, "body_name", "");
                    break;
                case "check_part_body_interference":
                    doneLabel = "Parça girişim testi: " + GetString(output, "interfering_pair_count", "0") + " çakışma";
                    break;
                case "audit_cad_model":
                    doneLabel = "CAD model denetimi: " + GetString(output, "total_check3_faults", "0") + " hata";
                    break;
                case "extrude_face_convert_entities":
                    doneLabel = "Yüzey Convert+Extrude: " + GetString(output, "feature_name", "");
                    break;
                case "delete_face_patch":
                    doneLabel = "Yüzey silme/yama: " + GetString(output, "feature_name", "");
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
                                { "draft_angle_deg", Prop("number", "Draft acisi (derece cinsinden, varsayilan: 0).") },
                                { "feature_name", Prop("string", "Olusturulan ekstruzyon unsuruna atanacak ad (opsiyonel).") },
                                { "target_body_scope", Prop("string", "Cok govdeli parcada birlestirme kapsami: govde adi, 'largest' veya bos birakilirsa otomatik (opsiyonel).") }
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
                                { "draft_angle_deg", Prop("number", "Draft acisi (derece, varsayilan: 0).") },
                                { "feature_name", Prop("string", "Olusturulan kesme unsuruna atanacak ad (opsiyonel).") }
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
                                { "force_rebuild", Prop("boolean", "Denetim oncesi modeli yeniden olustur (ForceRebuild3, varsayilan: false; hizli salt-okunur denetim icin false birakin).") },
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
                                { "merge", Prop("boolean", "Mevcut kati govdelerle birlestir (varsayilan: true).") },
                                { "feature_name", Prop("string", "Olusturulan unsurun adi (opsiyonel).") }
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
                                { "select_all_sharp_edges", Prop("boolean", "Tum keskin (teget olmayan) kati model kenarlarini otomatik sec ve radyus uygula (varsayilan: false).") },
                                { "feature_name", Prop("string", "Olusturulan radyus unsuruna atanacak ad (opsiyonel).") }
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
                                },
                                { "feature_name", Prop("string", "Olusturulan Loft unsuruna atanacak ad (opsiyonel).") }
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
                                { "twist_angle_deg", Prop("number", "Yol boyunca burulma acisi (derece, varsayilan: 0.0).") },
                                { "feature_name", Prop("string", "Olusturulan Sweep unsuruna atanacak ad (opsiyonel).") }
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

            tools.Add(MakeToolDef("create_world_polygon_sketch",
                "3D dunya koordinatlarinda ([x,y,z,r], daire, elips, dogru, yay, coklu dongu) analitik eskiz olusturur.",
                new Dictionary<string, object>
                {
                    { "plane", Prop("string", "Hedef duzlem adi (varsayilan: 'Front').") },
                    { "points", PropPointList("3B dunya koordinatinda poligon noktalari: [[x, y, z], ...] veya kose radyuslu [[x, y, z, r_mm], ...].", 3, 4) },
                    { "polygons", new Dictionary<string, object> { { "type", "array" }, { "description", "Birden fazla kapali poligon dongusu listesi." }, { "items", PropPointList("Poligon nokta dizisi.", 3, 4) } } },
                    { "closed", Prop("boolean", "Poligon konturunu kapat (varsayilan: true).") },
                    { "sketch_name", Prop("string", "Olusturulacak eskize atanacak ad (opsiyonel).") },
                    { "circle_center_mm", PropNumVec3("Daire merkezi [x, y, z] (mm).") },
                    { "circle_diameter_mm", Prop("number", "Daire capi (mm).") },
                    { "centerline_start_mm", PropNumVec3("Yardimci eksen baslangic noktasi [x, y, z] (mm).") },
                    { "centerline_end_mm", PropNumVec3("Yardimci eksen bitis noktasi [x, y, z] (mm).") },
                    { "ellipse_center_mm", PropNumVec3("Elips merkezi [x, y, z] (mm).") },
                    { "ellipse_major_point_mm", PropNumVec3("Elips ana eksen ucu [x, y, z] (mm).") },
                    { "ellipse_minor_point_mm", PropNumVec3("Elips ikincil eksen ucu [x, y, z] (mm).") },
                    { "lines", new Dictionary<string, object> { { "type", "array" }, { "description", "3B dogru listesi: {start_mm, end_mm} veya [x1,y1,z1,x2,y2,z2]." }, { "items", new Dictionary<string, object> { { "type", "object" } } } } },
                    { "arcs", new Dictionary<string, object> { { "type", "array" }, { "description", "3 nokta yay listesi: {start_mm, mid_mm, end_mm} veya 9 sayili dizi." }, { "items", new Dictionary<string, object> { { "type", "object" } } } } }
                },
                null));

            tools.Add(MakeToolDef("create_3d_line_sketch",
                "Iki 3D nokta arasinda 3B cizim dogrusu (sweep yolu veya eksen) olusturur.",
                new Dictionary<string, object>
                {
                    { "start_mm", PropNumVec3("Baslangic noktasi [x, y, z] (mm).") },
                    { "end_mm", PropNumVec3("Bitis noktasi [x, y, z] (mm).") },
                    { "construction", Prop("boolean", "Yardimci/eksen cizgisi olarak olustur (varsayilan: false).") },
                    { "sketch_name", Prop("string", "Olusturulacak 3B eskize atanacak ad (opsiyonel).") }
                },
                new string[] { "start_mm", "end_mm" }));

            tools.Add(MakeToolDef("create_plane_from_points",
                "Bir baslangic noktasi ve normal dogrultusu/hedef noktasi ile dik referans duzlemi olusturur.",
                new Dictionary<string, object>
                {
                    { "origin_mm", PropNumVec3("Duzlem merkez/orijin noktasi [x, y, z] (mm).") },
                    { "normal_target_mm", PropNumVec3("Orijinden hedefe dogru normal vektor verecek 3B nokta [x, y, z] (mm).") },
                    { "normal_dir", PropNumVec3("Dogrudan normal dogrultu vektoru [nx, ny, nz] (normal_target_mm yerine).") },
                    { "plane_name", Prop("string", "Yeni referans duzleme atanacak ad (opsiyonel).") }
                },
                new string[] { "origin_mm" }));

            tools.Add(MakeToolDef("mirror_features",
                "Secili unsurlari veya kati govdeleri referans duzlemine gore aynalar (InsertMirrorFeature2).",
                new Dictionary<string, object>
                {
                    { "mirror_plane", Prop("string", "Aynalama duzlemi adi (orn: 'Right', varsayilan: 'Right').") },
                    { "feature_names", PropArray("Aynalanacak unsur adlari listesi.", "string") },
                    { "body_names", PropArray("Aynalanacak kati govde adlari listesi (feature_names yerine).", "string") },
                    { "geometry_pattern", Prop("boolean", "Geometri cogaltma modu (varsayilan: false).") },
                    { "merge", Prop("boolean", "Aynalanan govdeyi mevcut katiyla birlestir (varsayilan: true).") },
                    { "feature_name", Prop("string", "Olusacak ayna unsuruna atanacak ad (opsiyonel).") }
                },
                null));

            tools.Add(MakeToolDef("rename_feature",
                "Unsur agacindaki bir unsurun adini degistirir.",
                new Dictionary<string, object>
                {
                    { "current_name", Prop("string", "Mevcut unsur adi.") },
                    { "new_name", Prop("string", "Yeni unsur adi.") }
                },
                new string[] { "current_name", "new_name" }));

            tools.Add(MakeToolDef("delete_feature",
                "Unsur agacindan adlandirilmis unsurlari siler.",
                new Dictionary<string, object>
                {
                    { "feature_name", Prop("string", "Silinecek tekil unsur adi.") },
                    { "feature_names", PropArray("Toplu silinecek unsur adlari listesi.", "string") },
                    { "delete_absorbed", Prop("boolean", "Unsura bagli alt cizimleri de sil (varsayilan: true).") },
                    { "delete_children", Prop("boolean", "Bagimli cocuk unsurlari da sil (varsayilan: false).") }
                },
                null));

            tools.Add(MakeToolDef("list_bodies",
                "Aktif parcadaki katı (Solid) ve yuzey (Surface) govdelerini ad, hacim, alan ve yuzey/kenar sayisiyla listeler.",
                new Dictionary<string, object>(),
                null));

            tools.Add(MakeToolDef("combine_bodies",
                "Kati govdeleri boolean birlestirir, cikarir veya kesisimini alir (subtract/add/intersect).",
                new Dictionary<string, object>
                {
                    { "operation", Prop("string", "Islem turu: 'subtract' (varsayilan), 'add' veya 'intersect'.") },
                    { "main_body", Prop("string", "Ana (hedef) kati govde adi.") },
                    { "tool_bodies", PropArray("Isleme girecek arac (tool) govde adlari listesi.", "string") },
                    { "feature_name", Prop("string", "Olusan Combine unsuruna atanacak ad (opsiyonel).") }
                },
                new string[] { "main_body", "tool_bodies" }));

            tools.Add(MakeToolDef("fillet_edges_safe",
                "Aralik/aci filtreli, geri donus yaricapli ve zaman butceli guvenli kenar radyusu uygular.",
                new Dictionary<string, object>
                {
                    { "radius_mm", Prop("number", "Hedef radyus yaricapi (mm, > 0).") },
                    { "edge_coordinates", PropPointList("Secilecek B-Rep kenar orta noktalari [[x, y, z], ...] (mm).", 3, 3) },
                    { "select_all_sharp_edges", Prop("boolean", "Filtre kapsamindaki tum keskin kenarlari sec (varsayilan: false).") },
                    { "min_xyz_mm", PropNumVec3("Min koordinat siniri [x_min, y_min, z_min] (mm).") },
                    { "max_xyz_mm", PropNumVec3("Max koordinat siniri [x_max, y_max, z_max] (mm).") },
                    { "min_angle_deg", Prop("number", "Minimum kenar ic acisi filtresi (derece, varsayilan: 0.0).") },
                    { "max_angle_deg", Prop("number", "Maksimum kenar ic acisi filtresi (derece, varsayilan: 180.0).") },
                    { "min_edge_length_mm", Prop("number", "Minimum kenar uzunlugu filtresi (mm, varsayilan: 0.0).") },
                    { "fallback_radii_mm", PropArray("Ana yaricap basarisiz olursa tekil kenarlarda sirayla denenecek daha kucuk yaricaplar (mm).", "number") },
                    { "per_edge_fallback", Prop("boolean", "Toplu fillet basarisiz olursa tek tek kenar fallback uygula (varsayilan: true).") },
                    { "max_seconds", Prop("number", "Tekil fallback dongusu icin azami zaman butcesi (saniye, varsayilan: 45, tavan: 120).") }
                },
                new string[] { "radius_mm" }));

            tools.Add(MakeToolDef("inspect_cfd_geometry",
                "B-Rep govdeyi CFD ag kalitesi acisindan denetler (min kenar, kucuk yuzey, dar aci, Check3, acik yuzey ve opsiyonel planar/split yuz listesi).",
                new Dictionary<string, object>
                {
                    { "min_edge_threshold_mm", Prop("number", "Kisa kenar esigi (mm, varsayilan 5.0)") },
                    { "min_face_area_threshold_mm2", Prop("number", "Dar yuzey alan esigi (mm^2, varsayilan 25.0)") },
                    { "acute_angle_threshold_deg", Prop("number", "Dar dihedral aci esigi (derece, varsayilan 45.0)") },
                    { "force_rebuild", Prop("boolean", "Denetim oncesi ForceRebuild3 calistir (varsayilan false)") },
                    { "include_check3", Prop("boolean", "SolidWorks B-Rep Check3 kontrolunu calistir (varsayilan true)") },
                    { "include_dihedral_angles", Prop("boolean", "Kenar dihedral acilarini hesapla (varsayilan true)") },
                    { "max_items", Prop("integer", "Dondurulecek azami liste ogesi (0 = sinirsiz, varsayilan 200)") },
                    { "include_planar_and_split_faces", Prop("boolean", "Tum Plane ve SplitLine yuzeylerini en kisa kenar bilgisiyle dondur (varsayilan false)") }
                },
                null));

            tools.Add(MakeToolDef("capture_views",
                "Aktif belgeden coklu acili PNG goruntu yakalar.",
                new Dictionary<string, object>
                {
                    { "output_dir", Prop("string", "Cikti klasor yolu (bos birakilirsa workspace output/ kullanilir).") },
                    { "prefix", Prop("string", "PNG dosya adi oneki (varsayilan: 'view').") },
                    { "views", PropArray("Kamera acilari listesi: ['iso', 'front', 'top', 'right', 'left', 'back', 'bottom'].", "string") },
                    { "width", Prop("integer", "Goruntu genisligi piksel (varsayilan: 1400).") },
                    { "height", Prop("integer", "Goruntu yuksekligi piksel (varsayilan: 950).") }
                },
                null));

            tools.Add(MakeToolDef("hide_ref_geometry",
                "Aktif belgedeki tum referans duzlemlerini ve eskizleri gizleyerek temiz 3B gorunum saglar.",
                new Dictionary<string, object>(),
                null));

            tools.Add(MakeToolDef("inspect_faces",
                "Aktif katidaki B-Rep yuzeylerini (alan, tip, normal, sinir kutusu, opsiyonel ornek noktalar) filtreleyip listeler.",
                new Dictionary<string, object>
                {
                    { "min_area_mm2", Prop("number", "Minimum yuzey alani filtresi (mm^2).") },
                    { "surface_type", Prop("string", "Yuzey tipi filtresi (Plane, BSplineSurface, Cylinder, Cone, Sphere, Torus).") },
                    { "feature_name_contains", Prop("string", "Unsur adi alt dize filtresi.") },
                    { "normal_filter", PropNumVec3("Hedef normal dogrultu vektoru [nx, ny, nz].") },
                    { "min_normal_dot", Prop("number", "normal_filter ile minimum nokta carpimi esigi (-1..1, varsayilan: 0.5).") },
                    { "bbox_min_mm", PropNumVec3("Sinir kutusu alt kose filtresi [x_min, y_min, z_min] (mm).") },
                    { "bbox_max_mm", PropNumVec3("Sinir kutusu ust kose filtresi [x_max, y_max, z_max] (mm).") },
                    { "include_samples", Prop("boolean", "Yuzey uzerinde ornek nokta dizisi uret (varsayilan false).") },
                    { "include_tess", Prop("boolean", "Tessellation sinir kutusu hesapla (varsayilan false).") }
                },
                null));

            tools.Add(MakeToolDef("split_line_project",
                "2B eskizi secili hedef yuzeylere yansitarak Ayrilma Cizgisi (Split Line Projection) olusturur; flip_direction verilmezse hedefe isabet eden yonu otomatik dogrular.",
                new Dictionary<string, object>
                {
                    { "sketch_name", Prop("string", "Yansitilacak 2B eskiz adi.") },
                    { "face_points_mm", PropPointList("Hedef yuzey uzerindeki yakin noktalar [[x, y, z], ...] (mm).", 3, 3) },
                    { "face_indices", PropArray("Hedef yuzey indeksleri (face_points_mm yerine veya birlikte).", "integer") },
                    { "single_direction", Prop("boolean", "Tek yone yansit (varsayilan: true).") },
                    { "flip_direction", Prop("boolean", "Yansitma yonunu elle cevir (bos birakilirsa otomatik dogrular).") },
                    { "feature_name", Prop("string", "Olusturulacak SplitLine unsuruna atanacak ad (opsiyonel).") },
                    { "max_face_dist_mm", Prop("number", "Nokta-yuzey eslestirme azami mesafesi (mm, varsayilan: 15.0).") }
                },
                new string[] { "sketch_name" }));

            tools.Add(MakeToolDef("inspect_shell_profile",
                "Secilen katı govde yuzeyinin belirtilen eksen boyunca kesit aralik profilini ve opsiyonel Loft kesit noktalarini dondurur.",
                new Dictionary<string, object>
                {
                    { "face_index", Prop("integer", "Incelenecek yuzey indeksi (varsayilan: 0).") },
                    { "bin_size_mm", Prop("number", "Eksen boyunca dilim kalinligi (mm, varsayilan: 100.0).") },
                    { "body_name", Prop("string", "Hedef kati govde adi (bos birakilirsa en buyuk govde secilir).") },
                    { "axis", Prop("string", "Kesit alinacagi ana eksen: 'x', 'y' veya 'z' (varsayilan: 'x').") },
                    { "band_min_mm", Prop("number", "Istege bagli ikincil eksen alt siniri filtresi (mm).") },
                    { "band_max_mm", Prop("number", "Istege bagli ikincil eksen ust siniri filtresi (mm).") },
                    { "crest_offset_mm", Prop("number", "Tepe kotu altindaki ust kenar olcum payi (mm, varsayilan: 25.0).") },
                    { "loft_feature_name", Prop("string", "3B dunya noktalarini okuyacak istege bagli Loft unsur adi.") }
                },
                null));

            tools.Add(MakeToolDef("inspect_sketch",
                "Mevcut bir eskizin tum dogru/yay segmentlerini 3B dunya koordinatlarinda (mm) dondurur.",
                new Dictionary<string, object>
                {
                    { "sketch_name", Prop("string", "Incelenecek 2B/3B eskizin adi.") }
                },
                new string[] { "sketch_name" }));

            tools.Add(MakeToolDef("replace_sketch_polygon",
                "Mevcut bir eskizin geometrisini 3B dunya koordinatli ([x,y,z] veya [x,y,z,r]) analitik poligonla gunceller.",
                new Dictionary<string, object>
                {
                    { "sketch_name", Prop("string", "Guncellenecek mevcut eskiz adi.") },
                    { "points", PropPointList("Yeni 3B dunya poligon noktalari: [[x, y, z], ...] veya [[x, y, z, r_mm], ...].", 3, 4) },
                    { "closed", Prop("boolean", "Poligon konturunu kapat (varsayilan: true).") }
                },
                new string[] { "sketch_name", "points" }));

            tools.Add(MakeToolDef("thicken_face_to_solid_body",
                "Secili yuzeyden 0 mm Offset Surface alip disa dogru Merge=OFF kalinlastirma (Thicken) ile ayri 3B kati govde olusturur.",
                new Dictionary<string, object>
                {
                    { "face_index", Prop("integer", "Hedef yuzey indeksi (opsiyonel).") },
                    { "face_point_mm", PropNumVec3("Hedef yuzeyi secmek icin 3B nokta [x, y, z] (mm).") },
                    { "feature_name_filter", Prop("string", "Hedef yuzeyin ait oldugu unsur adi filtresi (orn: 'SplitLine_...').") },
                    { "thickness_mm", Prop("number", "Kalinlastirma miktari (mm, > 0, varsayilan: 5.0).") },
                    { "body_name", Prop("string", "Olusan ayri katı govde ve Thicken unsuruna atanacak ad.") },
                    { "offset_feature_name", Prop("string", "Olusan 0 mm Offset Surface unsuruna atanacak ad (opsiyonel).") },
                    { "source_body_index", Prop("integer", "Kaynak kati govde indeksi (varsayilan: 0).") },
                    { "max_face_dist_mm", Prop("number", "face_point_mm eslesme toleransi (mm, varsayilan: 20.0).") }
                },
                new string[] { "thickness_mm" }));

            tools.Add(MakeToolDef("check_part_body_interference",
                "Cok govdeli Parca belgesinde tum kati govdeler icin Check3, Parasolid cakisma hacmi ve ClosestDistance temas kontrolu yapar.",
                new Dictionary<string, object>
                {
                    { "main_body_name", Prop("string", "Ana (ilk) govdeye atanacak istege bagli ad.") }
                },
                null));

            tools.Add(MakeToolDef("audit_cad_model",
                "Aktif Parca belgesinde genel B-Rep Check3, unsur agaci hata taramasi, govdeler arasi temas/cakisma testi, opsiyonel SplitLine duzlemsellik kontrolu ve istege bagli STEP AP214 geri-acma (round-trip) dogrulamasi yapar.",
                new Dictionary<string, object>
                {
                    { "step_file_path", Prop("string", "Istege bagli round-trip dogrulanacak STEP dosyasi yolu (tam yol veya output/ goreli adi).") },
                    { "include_check3", Prop("boolean", "SolidWorks Check3 topoloji hata kontrolunu calistir (varsayilan: true).") },
                    { "include_mesh_enemies", Prop("boolean", "Kisa kenar, dar yuzey ve dar dihedral aci taramasini calistir (varsayilan: true).") },
                    { "split_feature_names", PropArray("Duzlemselligi (flushness) dogrulanacak SplitLine unsur adlari listesi (opsiyonel).", "string") },
                    { "primary_body_name", Prop("string", "Temas ve SplitLine kontrolleri icin ana govde adi (bos birakilirsa en fazla yuzeyli govde secilir).") },
                    { "contact_body_names", PropArray("Ana govde ile temas/cakisma kontrolu yapilacak ikincil govde adlari (bos birakilirsa tum ikincil govdeler test edilir).", "string") },
                    { "bbox_tolerance_mm", Prop("number", "STEP round-trip sinir kutusu fark toleransi (mm, varsayilan: 0.05).") }
                },
                null));

            tools.Add(MakeToolDef("extrude_face_convert_entities",
                "Duzlemsel SplitLine yuzeyi uzerinde Convert Entities cizimi acip yalnizca secili kati govde kapsamiyla Boss-Extrude olusturur ve Delta V > 0 yon dogrulamasi yapar.",
                new Dictionary<string, object>
                {
                    { "feature_name_filter", Prop("string", "Hedef duzlemsel yuzeyin ait oldugu unsur adi filtresi.") },
                    { "face_point_mm", PropNumVec3("Hedef yuzeyin uzerindeki veya en yakin 3B nokta [x, y, z] (mm).") },
                    { "max_face_area_mm2", Prop("number", "Yuzey secimi ust alan siniri (mm^2, varsayilan: 15000.0).") },
                    { "depth_mm", Prop("number", "Ekstruzyon derinligi (mm, > 0, varsayilan: 10.0).") },
                    { "target_body_scope", Prop("string", "Ekstruzyonun birlesecegi hedef govde adi veya 'largest' (varsayilan: 'largest').") },
                    { "sketch_name", Prop("string", "Convert Entities ile olusacak eskize atanacak ad (opsiyonel).") },
                    { "feature_name", Prop("string", "Olusacak Boss-Extrude unsuruna atanacak ad (opsiyonel).") },
                    { "ensure_positive_volume_delta", Prop("boolean", "Hacim artisi <= 0 ise ekstruzyon yonunu otomatik cevirip dogrula (varsayilan: true).") }
                },
                new string[] { "depth_mm" }));

            tools.Add(MakeToolDef("delete_face_patch",
                "Secili yuzeyleri Delete Face -> Delete and Patch ile silip komsu yuzeylerle hemzemin bicimde yamalar.",
                new Dictionary<string, object>
                {
                    { "face_indices", PropArray("Silinecek/yamalanacak yuzey indeksleri.", "integer") },
                    { "feature_name_filter", Prop("string", "Yuzeyleri secilecek unsur adi filtresi (face_indices verilmezse).") },
                    { "target_body_scope", Prop("string", "Hedef kati govde adi veya 'largest' (varsayilan: 'largest').") },
                    { "option", Prop("integer", "InsertDeleteFace secenegi (0=Delete, 1=Delete and Patch, 2=Delete and Fill; varsayilan: 1).") },
                    { "feature_name", Prop("string", "Olusturulan DeleteFace unsuruna atanacak ad (opsiyonel).") }
                },
                null));

            return tools;
        }

        private static Dictionary<string, object> MakeToolDef(
            string name,
            string description,
            Dictionary<string, object> properties,
            string[] required)
        {
            var schema = new Dictionary<string, object>
            {
                { "type", "object" },
                { "properties", properties ?? new Dictionary<string, object>() }
            };
            if (required != null && required.Length > 0)
            {
                schema["required"] = required;
            }
            return new Dictionary<string, object>
            {
                { "name", name },
                { "description", description },
                { "inputSchema", schema }
            };
        }

        private static Dictionary<string, object> PropArray(string description, string itemType)
        {
            return new Dictionary<string, object>
            {
                { "type", "array" },
                { "description", description },
                { "items", new Dictionary<string, object> { { "type", itemType } } }
            };
        }

        private static Dictionary<string, object> PropNumVec3(string description)
        {
            return new Dictionary<string, object>
            {
                { "type", "array" },
                { "description", description },
                { "items", new Dictionary<string, object> { { "type", "number" } } },
                { "minItems", 3 },
                { "maxItems", 3 }
            };
        }

        private static Dictionary<string, object> PropPointList(string description, int minItems, int maxItems)
        {
            return new Dictionary<string, object>
            {
                { "type", "array" },
                { "description", description },
                {
                    "items", new Dictionary<string, object>
                    {
                        { "type", "array" },
                        { "items", new Dictionary<string, object> { { "type", "number" } } },
                        { "minItems", minItems },
                        { "maxItems", maxItems }
                    }
                }
            };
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

        private static bool? GetNullableBool(Dictionary<string, object> args, string key)
        {
            if (args != null && args.ContainsKey(key) && args[key] != null)
            {
                if (args[key] is bool) return (bool)args[key];
                bool parsed;
                if (bool.TryParse(Convert.ToString(args[key]), out parsed)) return parsed;
            }
            return null;
        }

        private static List<int> GetIntList(Dictionary<string, object> args, string key)
        {
            var result = new List<int>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;
            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;
            foreach (object item in outer)
            {
                if (item != null) result.Add(Convert.ToInt32(Math.Round(Convert.ToDouble(item, CultureInfo.InvariantCulture))));
            }
            return result;
        }

        private static List<List<double[]>> GetPolygons4DList(Dictionary<string, object> args, string key)
        {
            var result = new List<List<double[]>>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;
            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;
            foreach (object polyObj in outer)
            {
                IEnumerable ptsEnum = polyObj as IEnumerable;
                if (ptsEnum == null || polyObj is string) continue;
                var poly = new List<double[]>();
                foreach (object ptObj in ptsEnum)
                {
                    IEnumerable coords = ptObj as IEnumerable;
                    if (coords == null || ptObj is string) continue;
                    var vals = new List<double>();
                    foreach (object c in coords) vals.Add(Convert.ToDouble(c, CultureInfo.InvariantCulture));
                    if (vals.Count >= 3)
                    {
                        double r = vals.Count >= 4 ? vals[3] : 0.0;
                        poly.Add(new double[] { vals[0], vals[1], vals[2], r });
                    }
                }
                if (poly.Count > 0) result.Add(poly);
            }
            return result;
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

        private static List<double[]> GetPoints4DList(Dictionary<string, object> args, string key)
        {
            var result = new List<double[]>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;
            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;
            foreach (object item in outer)
            {
                if (item == null) continue;
                IEnumerable coords = item as IEnumerable;
                if (coords != null && !(item is string))
                {
                    var vals = new List<double>();
                    foreach (object c in coords) vals.Add(Convert.ToDouble(c, CultureInfo.InvariantCulture));
                    if (vals.Count >= 3)
                    {
                        double r = vals.Count >= 4 ? vals[3] : 0.0;
                        result.Add(new double[] { vals[0], vals[1], vals[2], r });
                    }
                }
            }
            return result;
        }

        private static List<double> GetDoubleList(Dictionary<string, object> args, string key)
        {
            var result = new List<double>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;
            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;
            foreach (object item in outer)
            {
                if (item != null) result.Add(Convert.ToDouble(item, CultureInfo.InvariantCulture));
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

        private static List<double[]> GetLines3DList(Dictionary<string, object> args, string key)
        {
            var result = new List<double[]>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;
            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;
            foreach (object item in outer)
            {
                if (item == null) continue;
                var dict = item as Dictionary<string, object>;
                if (dict != null)
                {
                    double[] s = GetDoubleArray(dict, "start_mm");
                    double[] e = GetDoubleArray(dict, "end_mm");
                    if (s != null && s.Length >= 3 && e != null && e.Length >= 3)
                    {
                        result.Add(new double[] { s[0], s[1], s[2], e[0], e[1], e[2] });
                    }
                    continue;
                }
                IEnumerable coords = item as IEnumerable;
                if (coords != null && !(item is string))
                {
                    var vals = new List<double>();
                    foreach (object c in coords) vals.Add(Convert.ToDouble(c, CultureInfo.InvariantCulture));
                    if (vals.Count >= 6)
                    {
                        result.Add(new double[] { vals[0], vals[1], vals[2], vals[3], vals[4], vals[5] });
                    }
                }
            }
            return result;
        }

        private static List<double[]> GetArcs3DList(Dictionary<string, object> args, string key)
        {
            var result = new List<double[]>();
            if (args == null || !args.ContainsKey(key) || args[key] == null) return result;
            IEnumerable outer = args[key] as IEnumerable;
            if (outer == null || args[key] is string) return result;
            foreach (object item in outer)
            {
                if (item == null) continue;
                var dict = item as Dictionary<string, object>;
                if (dict != null)
                {
                    double[] s = GetDoubleArray(dict, "start_mm");
                    double[] m = GetDoubleArray(dict, "mid_mm");
                    double[] e = GetDoubleArray(dict, "end_mm");
                    if (s != null && s.Length >= 3 && m != null && m.Length >= 3 && e != null && e.Length >= 3)
                    {
                        result.Add(new double[] { s[0], s[1], s[2], m[0], m[1], m[2], e[0], e[1], e[2] });
                    }
                    continue;
                }
                IEnumerable coords = item as IEnumerable;
                if (coords != null && !(item is string))
                {
                    var vals = new List<double>();
                    foreach (object c in coords) vals.Add(Convert.ToDouble(c, CultureInfo.InvariantCulture));
                    if (vals.Count >= 9)
                    {
                        result.Add(new double[] { vals[0], vals[1], vals[2], vals[3], vals[4], vals[5], vals[6], vals[7], vals[8] });
                    }
                }
            }
            return result;
        }
    }
}
