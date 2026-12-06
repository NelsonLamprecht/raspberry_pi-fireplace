"""
Builds a fireplace scene in Unreal Engine 5 and renders it with the Movie Render Queue (MRQ).

This script runs INSIDE the Unreal Editor. FireplaceUnreal (src/Fireplace.Unreal) starts the editor like this:

    UnrealEditor-Cmd.exe FireplaceUE.uproject -ExecutePythonScript="fireplace_unreal.py" -unattended -nosplash ...

and passes its settings in a small JSON file whose path is in the FIREPLACE_UE_SETTINGS environment variable
(a file is much easier than squeezing arguments through Unreal's own command-line parser). When the script is
done it writes a result JSON file (path given in the settings) and closes the editor.

What it makes (all in /Game/Fireplace, so you can open and tweak it in the editor afterwards):

    Fireplace_Map            the level: brick fireplace, logs, glowing embers, lights, camera, post-process
    M_Brick, M_Stone, ...    materials written as small HLSL snippets (no textures, nothing to download)
    NS_FireplaceFire         a COPY of the Niagara Fluids "Grid 3D Gas Fire" template (a real 3D gas simulation)
    LS_Fireplace             the Level Sequence: camera cut + flickering fire light intensity keys

then renders the sequence to PNG frames with Lumen global illumination, temporal sub-sampling (real motion blur)
and cinematic quality settings.

Units: Unreal works in CENTIMETRES, with X pointing forward (away from the camera here), Y to the right and Z up.
The layout copies blender/fireplace_scene.py (which is in metres, Y forward): Blender (x, y, z) m -> Unreal
(y * 100, x * 100, z * 100) cm.

Written for Unreal Engine 5.8 (needs 5.5 or newer for EditorPythonScripting.set_keep_python_script_alive).
It cannot be tested where it was written (no GPU, no Unreal), so every engine call that has changed name between
versions is wrapped in a helper that logs a warning instead of stopping the whole run.
"""
import json
import math
import os
import random
import traceback

import unreal


# ----------------------------------------------------------------------------------------------
# Settings and logging
# ----------------------------------------------------------------------------------------------
DEFAULTS = {
    "out_dir": "",             # where the PNG frames go (frame_0000.png, frame_0001.png ...)
    "result": "",              # where we write {"ok": true/false, "message": "..."} for the C# runner
    "frames": 90,              # frames to RENDER (the C# side asks for clip + cross-fade frames)
    "fps": 30,
    "width": 1920,
    "height": 1080,
    "warmup": 4.0,             # seconds the world is ticked before frame 0 so the fire is already burning
    "spatial_samples": 1,      # MRQ spatial samples: extra anti-aliasing / noise reduction per sub-frame
    "temporal_samples": 8,     # MRQ temporal samples: sub-frames blended into each frame = real motion blur
    "exposure": 5.0,           # fixed exposure in EV100 (see build_post_process for the maths)
    "fire_system": "",         # optional Niagara system to use instead of the Niagara Fluids template
    "fire_scale": 1.0,         # uniform scale of the fire actor
    "fire_offset": [0, 0, 0],  # extra offset of the fire actor, centimetres (X forward, Y right, Z up)
    "seed": 7,                 # random seed for the light flicker
    "keep_scene": False,       # True: render the saved map as it is (keeps your editor tweaks)
    "build_only": False,       # True: build and save the scene, but do not render
    "no_fire": False,          # True: leave the Niagara fire out (fast lighting preview)
}

ROOT = "/Game/Fireplace"
MAP_PATH = ROOT + "/Fireplace_Map"
SEQ_NAME = "LS_Fireplace"
FIRE_ASSET = ROOT + "/NS_FireplaceFire"

# Strong references to objects that must outlive this script's top-level code (the MRQ executor and our
# callback). Without these, Python's garbage collector could free them while the render is still running.
KEEP_ALIVE = []


def log(msg):
    # The C# runner shows every log line that starts with "FIREPLACE:".
    unreal.log("FIREPLACE: " + msg)


def warn(msg):
    unreal.log_warning("FIREPLACE: note: " + msg)


def load_settings():
    opt = dict(DEFAULTS)
    path = os.environ.get("FIREPLACE_UE_SETTINGS", "")
    if path and os.path.isfile(path):
        with open(path, "r", encoding="utf-8") as f:
            opt.update(json.load(f))
    else:
        warn("FIREPLACE_UE_SETTINGS not set; using defaults (frames go to <project>/Saved/FireplaceFrames)")
    if not opt["out_dir"]:
        opt["out_dir"] = os.path.join(unreal.Paths.project_saved_dir(), "FireplaceFrames")
    return opt


def write_result(opt, ok, message):
    if opt.get("result"):
        with open(opt["result"], "w", encoding="utf-8") as f:
            json.dump({"ok": ok, "message": message}, f)


def setp(obj, name, value):
    """set_editor_property that only warns when a property does not exist in this engine version."""
    try:
        obj.set_editor_property(name, value)
        return True
    except Exception as e:  # noqa: BLE001 - any engine-side error is reported and skipped
        warn("could not set %s.%s (%s)" % (type(obj).__name__, name, e))
        return False


def cm(blender_xyz):
    """Blender metres (x right, y forward, z up) -> Unreal centimetres (X forward, Y right, Z up)."""
    x, y, z = blender_xyz
    return unreal.Vector(y * 100.0, x * 100.0, z * 100.0)


# ----------------------------------------------------------------------------------------------
# Materials (HLSL "Custom" expressions: compact, and no texture files to license)
# ----------------------------------------------------------------------------------------------
# A tiny noise library shared by every material. HLSL in a Custom node is the body of a function, so helper
# functions are declared as members of a local struct (a well-known Unreal trick) and called as N.fbm(...).
NOISE_HLSL = """
struct NoiseLib
{
    // Cheap 3D hash -> 0..1. The constants are arbitrary large-ish numbers that scramble the bits well.
    float hash(float3 p)
    {
        p = frac(p * 0.3183099 + 0.1);
        p *= 17.0;
        return frac(p.x * p.y * p.z * (p.x + p.y + p.z));
    }

    // Value noise: hash the 8 corners of the lattice cell and blend them with a smooth (3t^2 - 2t^3) curve,
    // which has zero slope at the corners so the cells do not show.
    float noise(float3 x)
    {
        float3 i = floor(x);
        float3 f = frac(x);
        f = f * f * (3.0 - 2.0 * f);
        return lerp(lerp(lerp(hash(i + float3(0, 0, 0)), hash(i + float3(1, 0, 0)), f.x),
                         lerp(hash(i + float3(0, 1, 0)), hash(i + float3(1, 1, 0)), f.x), f.y),
                    lerp(lerp(hash(i + float3(0, 0, 1)), hash(i + float3(1, 0, 1)), f.x),
                         lerp(hash(i + float3(0, 1, 1)), hash(i + float3(1, 1, 1)), f.x), f.y), f.z);
    }

    // Fractal Brownian motion: 5 octaves, each twice as fine (2.03, slightly off 2 so the octaves do not line
    // up) and half as strong. The sum stays in 0..~0.97.
    float fbm(float3 p)
    {
        float s = 0.0;
        float a = 0.5;
        for (int k = 0; k < 5; k++)
        {
            s += a * noise(p);
            p *= 2.03;
            a *= 0.5;
        }
        return s;
    }
};
NoiseLib N;
"""

# Bricks laid in running bond on any wall, picked by the wall's facing direction.
# Output: rgb = base colour, a = roughness.
BRICK_HLSL = NOISE_HLSL + """
float3 n = abs(Nrm);
// Choose the two world axes that lie IN the surface: walls facing the camera use (Y, Z), side walls (X, Z),
// floors and tops (X, Y).
float2 uv = (n.x > n.y && n.x > n.z) ? P.yz : ((n.y > n.z) ? P.xz : P.xy);
// A standard brick is 21.5 x 6.5 cm; with a 1 cm mortar joint the repeat is 22.5 x 7.5 cm.
float2 b = uv / float2(22.5, 7.5);
float row = floor(b.y);
b.x += frac(row * 0.5);                 // every other row shifts half a brick (0 or 0.5)
float2 cell = floor(b);
float2 f = frac(b);
// Distance (cm) from this point to the nearest brick edge, along each axis.
float ex = min(f.x, 1.0 - f.x) * 22.5;
float ey = min(f.y, 1.0 - f.y) * 7.5;
// Joint half-width is 0.5 cm; the 0.35..0.6 ramp softens the edge so it does not alias.
float mortar = 1.0 - smoothstep(0.35, 0.6, min(ex, ey));
// Each brick gets its own shade from a hash of its cell, plus a little fine grain.
float h = N.hash(float3(cell, 3.7));
float grain = N.fbm(P * 0.35);
float3 brick = lerp(float3(0.28, 0.10, 0.06), float3(0.46, 0.20, 0.12), h) * (0.75 + 0.5 * grain);
float3 col = lerp(brick, float3(0.33, 0.31, 0.28) * (0.8 + 0.4 * grain), mortar);
// Soot: inside the firebox (behind the opening, X > 0 cm, within the 150 cm wide, 100 cm tall opening) the
// bricks get darker towards the top, where the smoke rolls along them. Blotchy fbm keeps it from looking uniform.
float inside = step(0.0, P.x) * step(abs(P.y), 80.0) * step(P.z, 105.0);
float soot = inside * saturate(0.35 + P.z / 120.0) * (0.6 + 0.6 * N.fbm(P * 0.05));
col *= 1.0 - 0.85 * saturate(soot);
return float4(col, lerp(0.85, 0.95, mortar));
"""

# Hearth / lintel stone: grey, slightly mottled.
STONE_HLSL = NOISE_HLSL + """
float m = N.fbm(P * 0.08);
float speck = N.noise(P * 1.7);
float3 col = float3(0.30, 0.29, 0.27) * (0.7 + 0.6 * m) * (0.9 + 0.2 * speck);
// Ash and soot on the hearth just in front of and under the fire (within ~60 cm of the centre line).
float ash = saturate(1.0 - length(P.xy - float2(20.0, 0.0)) / 90.0);
col = lerp(col, float3(0.12, 0.115, 0.11), ash * 0.8);
return float4(col, 0.8 - 0.2 * m);
"""

# Dark varnished mantel wood: grain runs along Y (the mantel is long in Y).
MANTEL_HLSL = NOISE_HLSL + """
float g = N.fbm(float3(P.y * 0.02, P.x * 0.6, P.z * 0.6));
float rings = frac(g * 9.0);
float3 col = lerp(float3(0.05, 0.025, 0.012), float3(0.12, 0.065, 0.03), rings);
return float4(col, 0.35 + 0.15 * g);
"""

# Bark on the logs. L is the LOCAL position on the engine cylinder (radius 50, height 100, axis = local Z), so
# the pattern stays glued to the log whatever its position. Ridges run along the log axis.
BARK_HLSL = NOISE_HLSL + """
float a = atan2(L.y, L.x);                        // angle around the log, -pi..pi
float ridges = N.fbm(float3(a * 6.0, L.z * 0.06, Seed));
float fine = N.noise(float3(a * 40.0, L.z * 0.5, Seed));
float3 col = lerp(float3(0.06, 0.04, 0.025), float3(0.20, 0.13, 0.08), ridges) * (0.8 + 0.3 * fine);
// Charring: the underside of every log (world normal pointing down, toward the embers) and its ends go black.
float under = saturate(-Nrm.z);
float ends = saturate((abs(L.z) - 40.0) / 10.0);
float charred = saturate(Char + under * 0.8 + ends);
col = lerp(col, float3(0.015, 0.013, 0.012), charred);
return float4(col, lerp(0.75, 0.95, charred));
"""

# Glowing cracks in the charred wood, slowly breathing. Output: emissive colour (rgb).
LOG_GLOW_HLSL = NOISE_HLSL + """
float a = atan2(L.y, L.x);
// Thin crack network: where the fbm sits in a narrow band around 0.5, i.e. the "contour lines" of the noise.
float c = N.fbm(float3(a * 3.0, L.z * 0.08, Seed + 11.0));
float crack = 1.0 - smoothstep(0.0, 0.03, abs(c - 0.5));
// Only on the charred underside (normal pointing down at the embers) and ends, where the wood actually burns.
float under = saturate(-Nrm.z);
float ends = saturate((abs(L.z) - 40.0) / 10.0);
float burn = saturate(Char + under + ends);
// Breathing: noise in time, 0.4 Hz main pulse; the 0.6..1.0 range keeps it from ever going fully dark.
float pulse = 0.6 + 0.4 * N.noise(float3(L.xy * 0.03, T * 0.4 + Seed));
// Orange-red embers (rgb roughly a 1300 K black body) scaled to Glow (in nits-ish units, see build_post_process).
return float3(1.0, 0.28, 0.05) * crack * burn * pulse * Glow;
"""

# The ember bed under the logs. Output: emissive (rgb).
EMBERS_HLSL = NOISE_HLSL + """
// Coals: fbm with a fast, slow drift in time so the hot spots crawl around like real embers.
float heat = N.fbm(float3(P.xy * 0.12, T * 0.15));
float hot = smoothstep(0.45, 0.75, heat);
float flick = 0.7 + 0.3 * N.noise(float3(P.xy * 0.05, T * 1.3));
// From deep red (cool coals) to yellow-orange (hottest) as "hot" rises.
float3 col = lerp(float3(0.9, 0.12, 0.02), float3(1.0, 0.45, 0.10), hot);
// Fade out toward the edge of the bed so it blends into the ash (radius ~55 cm around the fire centre).
float edge = saturate(1.0 - length((P.xy - float2(22.0, 0.0)) / float2(30.0, 55.0)));
return col * hot * flick * edge * Glow;
"""


def material_lib():
    return unreal.MaterialEditingLibrary


def get_or_create_material(name):
    """Returns an EMPTY material at /Game/Fireplace/<name> (re-using the asset if it exists, but wiping it)."""
    path = ROOT + "/" + name
    if unreal.EditorAssetLibrary.does_asset_exist(path):
        mat = unreal.EditorAssetLibrary.load_asset(path)
        material_lib().delete_all_material_expressions(mat)
        return mat
    tools = unreal.AssetToolsHelpers.get_asset_tools()
    return tools.create_asset(name, ROOT, unreal.Material, unreal.MaterialFactoryNew())


def custom_node(mat, code, inputs, output_type, x, y):
    lib = material_lib()
    node = lib.create_material_expression(mat, unreal.MaterialExpressionCustom, x, y)
    setp(node, "code", code)
    setp(node, "output_type", output_type)
    custom_inputs = []
    for name in inputs:
        ci = unreal.CustomInput()
        ci.set_editor_property("input_name", name)
        custom_inputs.append(ci)
    setp(node, "inputs", custom_inputs)
    setp(node, "description", "Fireplace")
    return node


def mask(mat, src, channels, x, y):
    lib = material_lib()
    m = lib.create_material_expression(mat, unreal.MaterialExpressionComponentMask, x, y)
    for c in "rgba":
        setp(m, c, c in channels)
    lib.connect_material_expressions(src, "", m, "")
    return m


def const(mat, value, x, y):
    c = material_lib().create_material_expression(mat, unreal.MaterialExpressionConstant, x, y)
    setp(c, "r", float(value))
    return c


def make_surface_material(name, hlsl, uses_local=False, seed=0.0, char=0.0, glow_hlsl=None, glow=0.0):
    """
    A lit, opaque material whose base colour + roughness come from one HLSL snippet (float4: rgb, roughness)
    and, optionally, emissive from a second snippet. Inputs available to the snippets:
      P   world position (cm)            Nrm  world vertex normal
      L   local (object) position (cm)   T    time (s), Seed / Char / Glow constants
    """
    lib = material_lib()
    mat = get_or_create_material(name)

    pos = lib.create_material_expression(mat, unreal.MaterialExpressionWorldPosition, -900, 0)
    nrm = lib.create_material_expression(mat, unreal.MaterialExpressionVertexNormalWS, -900, 150)
    local = None
    if uses_local:
        local = lib.create_material_expression(mat, unreal.MaterialExpressionLocalPosition, -900, 300)
    time = lib.create_material_expression(mat, unreal.MaterialExpressionTime, -900, 450)
    c_seed = const(mat, seed, -900, 600)
    c_char = const(mat, char, -900, 700)
    c_glow = const(mat, glow, -900, 800)

    def wire(node, names):
        sources = {"P": pos, "Nrm": nrm, "L": local, "T": time, "Seed": c_seed, "Char": c_char, "Glow": c_glow}
        for n in names:
            lib.connect_material_expressions(sources[n], "", node, n)

    names = ["P", "Nrm"] + (["L", "Seed", "Char"] if uses_local else [])
    surf = custom_node(mat, hlsl, names, unreal.CustomMaterialOutputType.CMOT_FLOAT4, -500, 0)
    wire(surf, names)
    rgb = mask(mat, surf, "rgb", -250, 0)
    rough = mask(mat, surf, "a", -250, 150)
    lib.connect_material_property(rgb, "", unreal.MaterialProperty.MP_BASE_COLOR)
    lib.connect_material_property(rough, "", unreal.MaterialProperty.MP_ROUGHNESS)

    if glow_hlsl:
        gnames = ["P", "Nrm", "T", "Glow"] + (["L", "Seed", "Char"] if uses_local else [])
        g = custom_node(mat, glow_hlsl, gnames, unreal.CustomMaterialOutputType.CMOT_FLOAT3, -500, 400)
        wire(g, gnames)
        lib.connect_material_property(g, "", unreal.MaterialProperty.MP_EMISSIVE_COLOR)

    lib.recompile_material(mat)
    return mat


def make_embers_material(glow):
    lib = material_lib()
    mat = get_or_create_material("M_Embers")
    pos = lib.create_material_expression(mat, unreal.MaterialExpressionWorldPosition, -900, 0)
    time = lib.create_material_expression(mat, unreal.MaterialExpressionTime, -900, 150)
    c_glow = const(mat, glow, -900, 300)
    node = custom_node(mat, EMBERS_HLSL, ["P", "T", "Glow"], unreal.CustomMaterialOutputType.CMOT_FLOAT3, -500, 0)
    lib.connect_material_expressions(pos, "", node, "P")
    lib.connect_material_expressions(time, "", node, "T")
    lib.connect_material_expressions(c_glow, "", node, "Glow")
    lib.connect_material_property(node, "", unreal.MaterialProperty.MP_EMISSIVE_COLOR)
    # Ash-black where the coals are not glowing.
    base = lib.create_material_expression(mat, unreal.MaterialExpressionConstant3Vector, -500, 300)
    setp(base, "constant", unreal.LinearColor(0.02, 0.018, 0.016, 1.0))
    lib.connect_material_property(base, "", unreal.MaterialProperty.MP_BASE_COLOR)
    lib.connect_material_property(const(mat, 0.95, -500, 450), "", unreal.MaterialProperty.MP_ROUGHNESS)
    lib.recompile_material(mat)
    return mat


def make_plaster_material():
    lib = material_lib()
    mat = get_or_create_material("M_Plaster")
    base = lib.create_material_expression(mat, unreal.MaterialExpressionConstant3Vector, -400, 0)
    setp(base, "constant", unreal.LinearColor(0.45, 0.40, 0.33, 1.0))   # warm off-white paint
    lib.connect_material_property(base, "", unreal.MaterialProperty.MP_BASE_COLOR)
    lib.connect_material_property(const(mat, 0.9, -400, 200), "", unreal.MaterialProperty.MP_ROUGHNESS)
    lib.recompile_material(mat)
    return mat


# ----------------------------------------------------------------------------------------------
# Level
# ----------------------------------------------------------------------------------------------
def actors():
    return unreal.get_editor_subsystem(unreal.EditorActorSubsystem)


def open_fresh_level():
    """Opens /Game/Fireplace/Fireplace_Map, creating it, or emptying it when it already exists."""
    les = unreal.get_editor_subsystem(unreal.LevelEditorSubsystem)
    if unreal.EditorAssetLibrary.does_asset_exist(MAP_PATH):
        les.load_level(MAP_PATH)
        everything = actors().get_all_level_actors()
        if everything:
            actors().destroy_actors(everything)
    else:
        les.new_level(MAP_PATH)


def spawn_mesh(label, mesh_path, location, scale, material, rotation=None):
    mesh = unreal.EditorAssetLibrary.load_asset(mesh_path)
    actor = actors().spawn_actor_from_object(mesh, location, rotation or unreal.Rotator(0, 0, 0))
    actor.set_actor_label(label)
    actor.set_actor_scale3d(scale)
    actor.static_mesh_component.set_material(0, material)
    return actor


def add_box(label, size_m, loc_m, material):
    """A box like blender's add_box: size and centre in Blender metres. The engine cube is 100 cm on a side."""
    sx, sy, sz = size_m
    # Size along Unreal X is Blender's Y size and vice versa (see cm()); 1 m = 1.0 scale of the 100 cm cube.
    return spawn_mesh(label, "/Engine/BasicShapes/Cube", cm(loc_m), unreal.Vector(sy, sx, sz), material)


def add_log(label, start_m, end_m, radius_m, material, roll):
    """A log from start to end (Blender metres). The engine cylinder is 100 cm across and 100 cm tall along Z."""
    a = cm(start_m)
    b = cm(end_m)
    mid = (a + b) * 0.5
    d = b - a
    length = d.length()
    # Lay the cylinder's Z axis along the log: pitch it 90 degrees down (Z -> X), then yaw it to the log direction.
    yaw = math.degrees(math.atan2(d.y, d.x))
    pitch = math.degrees(math.atan2(d.z, math.hypot(d.x, d.y))) - 90.0
    align = unreal.Rotator(0.0, pitch, yaw)      # unreal.Rotator takes (roll, pitch, yaw)
    # Before that, spin the cylinder about its own axis (a yaw about local Z) so logs sharing a material do not
    # show the same bark. compose_rotators(A, B) means "first A, then B".
    spin = unreal.Rotator(0.0, 0.0, float(roll))
    rot = unreal.MathLibrary.compose_rotators(spin, align)
    diameter_scale = radius_m * 2.0              # metres -> scale of the 100 cm cylinder (radius 0.1 m -> 0.2)
    return spawn_mesh(label, "/Engine/BasicShapes/Cylinder", mid, unreal.Vector(diameter_scale, diameter_scale, length / 100.0),
                      material, rot)


def build_room():
    brick = make_surface_material("M_Brick", BRICK_HLSL)
    stone = make_surface_material("M_Stone", STONE_HLSL)
    mantel = make_surface_material("M_Mantel", MANTEL_HLSL)
    plaster = make_plaster_material()

    # Same dimensions as blender/fireplace_scene.py (metres): 1.5 m wide, 0.7 m deep, 1.0 m tall opening.
    width, depth, height = 1.5, 0.7, 1.0
    add_box("Hearth", (3.6, 1.9, 0.12), (0, -0.25, -0.06), stone)
    add_box("BackWall", (3.6, 0.1, 2.6), (0, depth, 1.3), brick)
    add_box("SideL", (0.1, depth + 0.1, 1.9), (-width / 2 - 0.05, depth / 2, 0.95), brick)
    add_box("SideR", (0.1, depth + 0.1, 1.9), (width / 2 + 0.05, depth / 2, 0.95), brick)
    add_box("Lintel", (width + 0.4, depth + 0.1, 0.12), (0, depth / 2, height + 0.06), stone)
    add_box("SurroundL", (0.9, 0.35, 1.9), (-width / 2 - 0.55, -0.05, 0.95), brick)
    add_box("SurroundR", (0.9, 0.35, 1.9), (width / 2 + 0.55, -0.05, 0.95), brick)
    add_box("Above", (width + 2.0, 0.35, 0.9), (0, -0.05, height + 0.57), brick)
    add_box("Mantel", (width + 2.3, 0.5, 0.1), (0, -0.12, height + 1.07), mantel)
    # Extra (not in the Blender scene): a painted room wall and a floor, so a wide lens never sees the void.
    add_box("RoomWall", (9.0, 0.1, 3.2), (0, 0.8, 1.48), plaster)
    add_box("Floor", (9.0, 6.0, 0.1), (0, -2.0, -0.17), stone)


def build_logs(glow):
    bark = make_surface_material("M_Bark", BARK_HLSL, uses_local=True, seed=1.0, char=0.0, glow_hlsl=LOG_GLOW_HLSL, glow=glow)
    char = make_surface_material("M_BarkCharred", BARK_HLSL, uses_local=True, seed=5.0, char=0.6, glow_hlsl=LOG_GLOW_HLSL, glow=glow * 1.5)
    r = 0.105   # log radius in metres (about 21 cm thick: a real fireplace log)
    # The last number (degrees) turns each log about its own axis so the bark pattern differs.
    add_log("LogFrontL", (-0.62, 0.05, r), (0.12, 0.13, r), r, char, 20)
    add_log("LogFrontR", (-0.08, 0.24, r), (0.62, 0.17, r), r * 0.95, bark, 140)
    add_log("LogTop", (-0.42, 0.15, r * 2.35), (0.44, 0.21, r * 2.35), r * 0.9, char, 260)
    add_log("LogBack", (-0.52, 0.45, r), (0.52, 0.43, r), r, bark, 75)
    # Glowing ember bed: the engine plane is 100 x 100 cm, so scale (0.55, 1.1) gives 55 cm deep x 110 cm wide.
    embers = make_embers_material(glow)
    spawn_mesh("EmberBed", "/Engine/BasicShapes/Plane", cm((0, 0.22, 0.012)), unreal.Vector(0.55, 1.1, 1.0), embers)


def find_fire_template():
    """Finds the Niagara Fluids 'Grid 3D Gas Fire' template wherever this engine version keeps it."""
    reg = unreal.AssetRegistryHelpers.get_asset_registry()
    try:
        reg.scan_paths_synchronous(["/NiagaraFluids"], True)
    except Exception:  # noqa: BLE001
        pass
    best, best_score = None, -999
    for a in reg.get_assets_by_path("/NiagaraFluids", recursive=True):
        try:
            cls = str(a.asset_class_path.asset_name)
        except Exception:  # noqa: BLE001 - very old engines used asset_class
            cls = str(a.asset_class)
        name = str(a.asset_name)
        low = name.lower()
        if cls != "NiagaraSystem" or "fire" not in low:
            continue
        # Prefer a 3D gas fire; avoid explosions, fireballs, flamethrowers and moving variants.
        score = 0
        score += 3 if "3d" in low else 0
        score += 2 if "gas" in low else 0
        for bad in ("explosion", "ball", "thrower", "moving", "2d", "cine"):
            score -= 5 if bad in low else 0
        log("fire candidate %s (score %d)" % (a.package_name, score))
        if score > best_score:
            best, best_score = "%s.%s" % (a.package_name, name), score
    return best


def build_fire(opt):
    if opt["no_fire"]:
        log("--no-fire: leaving the fire out")
        return
    source = opt["fire_system"]
    if unreal.EditorAssetLibrary.does_asset_exist(FIRE_ASSET) and not source:
        # Keep the copy from an earlier run: any tweaks you made to it in the Niagara editor survive.
        system = unreal.EditorAssetLibrary.load_asset(FIRE_ASSET)
        log("using existing " + FIRE_ASSET)
    else:
        source = source or find_fire_template()
        if not source:
            warn("no Niagara Fluids fire template found. Is the Niagara Fluids plugin enabled? Rendering without fire.")
            return
        if source.startswith("/Game/"):
            system = unreal.EditorAssetLibrary.load_asset(source)
        else:
            # Duplicate the engine template into the project so it can be edited and is saved with the scene.
            if unreal.EditorAssetLibrary.does_asset_exist(FIRE_ASSET):
                unreal.EditorAssetLibrary.delete_asset(FIRE_ASSET)
            system = unreal.EditorAssetLibrary.duplicate_asset(source, FIRE_ASSET)
        log("fire system: " + source)
    if system is None:
        warn("could not load the fire system; rendering without fire")
        return
    off = opt["fire_offset"]
    # On top of the logs, like the Blender fire source at (0, 0.2, 0.19) m.
    loc = cm((0, 0.2, 0.19)) + unreal.Vector(off[0], off[1], off[2])
    fire = actors().spawn_actor_from_object(system, loc, unreal.Rotator(0, 0, 0))
    fire.set_actor_label("Fire")
    s = float(opt["fire_scale"])
    fire.set_actor_scale3d(unreal.Vector(s, s, s))


def build_lights(opt):
    """Two warm point lights in the fire (flickered by the sequence) and a dim cool fill from the room."""
    lights = []
    # (label, Blender position, base intensity in candelas, colour temperature in kelvin)
    # 40 cd lights a wall 1 m away with 40 lux; with the 25 % albedo of brick that is ~3 nits, a little under the
    # 4-nit mid grey of the default EV100 5 exposure (see build_post_process): a dim, fire-lit room.
    for label, pos, cd, kelvin in (("FireLightMain", (0, -0.05, 0.35), 40.0, 1900.0),
                                   ("FireLightLow", (0.15, 0.15, 0.2), 18.0, 1600.0)):
        light = actors().spawn_actor_from_class(unreal.PointLight, cm(pos), unreal.Rotator(0, 0, 0))
        light.set_actor_label(label)
        comp = light.point_light_component
        setp(comp, "intensity_units", unreal.LightUnits.CANDELAS)
        setp(comp, "intensity", cd)
        setp(comp, "use_temperature", True)
        setp(comp, "temperature", kelvin)
        setp(comp, "source_radius", 20.0)        # cm: soft shadows, like a flame that is ~40 cm across
        setp(comp, "attenuation_radius", 1500.0)
        setp(comp, "mobility", unreal.ComponentMobility.MOVABLE)
        lights.append((light, cd))

    fill = actors().spawn_actor_from_class(unreal.RectLight, cm((0, -3.0, 2.4)), unreal.Rotator(0, -30, 0))
    fill.set_actor_label("RoomFill")
    comp = fill.rect_light_component
    setp(comp, "intensity_units", unreal.LightUnits.CANDELAS)
    setp(comp, "intensity", 3.0)
    setp(comp, "light_color", unreal.Color(r=140, g=160, b=255, a=255))   # cool moonlight-blue
    setp(comp, "source_width", 300.0)
    setp(comp, "source_height", 150.0)
    setp(comp, "cast_shadows", False)
    return lights


def build_camera():
    # Blender camera at (0, -3.1, 0.95) m looking at (0, 0.2, 0.62) m, 32 mm lens, f/5.6.
    eye = cm((0, -3.1, 0.95))
    target = cm((0, 0.2, 0.62))
    d = target - eye
    pitch = math.degrees(math.atan2(d.z, math.hypot(d.x, d.y)))   # about -5.7 degrees: looking slightly down
    cam = actors().spawn_actor_from_class(unreal.CineCameraActor, eye, unreal.Rotator(0, pitch, 0))
    cam.set_actor_label("Camera")
    cc = cam.get_cine_camera_component()
    fb = unreal.CameraFilmbackSettings()
    fb.set_editor_property("sensor_width", 36.0)      # full-frame width in mm ...
    fb.set_editor_property("sensor_height", 20.25)    # ... cropped to 16:9 (36 / 16 * 9)
    setp(cc, "filmback", fb)
    setp(cc, "current_focal_length", 32.0)
    setp(cc, "current_aperture", 5.6)
    focus = unreal.CameraFocusSettings()
    focus.set_editor_property("focus_method", unreal.CameraFocusMethod.MANUAL)
    focus.set_editor_property("manual_focus_distance", d.length())
    setp(cc, "focus_settings", focus)
    return cam


def build_post_process(opt):
    ppv = actors().spawn_actor_from_class(unreal.PostProcessVolume, unreal.Vector(0, 0, 0), unreal.Rotator(0, 0, 0))
    ppv.set_actor_label("PostProcess")
    setp(ppv, "unbound", True)   # affects the whole level
    s = ppv.settings

    def ov(name, value):
        # Each post-process setting only takes effect when its "override_<name>" flag is on.
        setp(s, "override_" + name, True)
        setp(s, name, value)

    # Exposure. A fixed exposure keeps the brightness from "breathing" as the fire flickers. With the extended
    # luminance range (on in DefaultEngine.ini) min/max brightness are EV100 values, and setting both to the same
    # number pins the exposure: EV100 5 puts mid grey at 12.5 * 2^5 / 100 = 4 nits, right for a fire-lit room.
    ov("auto_exposure_method", unreal.AutoExposureMethod.AEM_HISTOGRAM)
    ov("auto_exposure_min_brightness", float(opt["exposure"]))
    ov("auto_exposure_max_brightness", float(opt["exposure"]))
    ov("auto_exposure_bias", 0.0)
    # Lumen for both indirect light and reflections.
    ov("dynamic_global_illumination_method", unreal.DynamicGlobalIlluminationMethod.LUMEN)
    ov("reflection_method", unreal.ReflectionMethod.LUMEN)
    ov("lumen_scene_lighting_quality", 2.0)
    ov("lumen_scene_detail", 2.0)
    ov("lumen_final_gather_quality", 2.0)
    # A gentle filmic look: soft bloom on the flames, light vignette, a touch of grain.
    ov("bloom_intensity", 0.6)
    ov("vignette_intensity", 0.35)
    ov("film_grain_intensity", 0.08)
    ov("motion_blur_amount", 0.5)
    ov("white_temp", 5200.0)   # slightly cool white point keeps the fire from going all orange
    setp(ppv, "settings", s)


# ----------------------------------------------------------------------------------------------
# Sequence: camera cut + light flicker
# ----------------------------------------------------------------------------------------------
class Noise1D:
    """Smooth 1D value noise: random values at whole numbers, blended with the 3t^2 - 2t^3 curve. Range -1..1."""

    def __init__(self, rng, size=1024):
        self.v = [rng.uniform(-1.0, 1.0) for _ in range(size)]

    def __call__(self, t):
        i = int(math.floor(t))
        f = t - i
        f = f * f * (3.0 - 2.0 * f)
        a = self.v[i % len(self.v)]
        b = self.v[(i + 1) % len(self.v)]
        return a + (b - a) * f


def get_or_create_sequence(frames, fps):
    path = ROOT + "/" + SEQ_NAME
    if unreal.EditorAssetLibrary.does_asset_exist(path):
        seq = unreal.EditorAssetLibrary.load_asset(path)
        for b in list(seq.get_bindings()):
            b.remove()
        for t in list(seq.get_tracks()):
            seq.remove_track(t)
    else:
        tools = unreal.AssetToolsHelpers.get_asset_tools()
        seq = tools.create_asset(SEQ_NAME, ROOT, unreal.LevelSequence, unreal.LevelSequenceFactoryNew())
    seq.set_display_rate(unreal.FrameRate(fps, 1))
    seq.set_playback_start(0)
    seq.set_playback_end(frames)     # exclusive: frames 0 .. frames-1
    return seq


def binding_id(seq, binding):
    # The name of this call changed between 5.x versions; try the newest first.
    for attempt in (lambda: seq.get_portable_binding_id(seq, binding),
                    lambda: seq.get_binding_id(binding),
                    lambda: seq.make_binding_id(binding, unreal.MovieSceneObjectBindingSpace.LOCAL),
                    lambda: binding.get_binding_id()):
        try:
            return attempt()
        except Exception:  # noqa: BLE001
            continue
    raise RuntimeError("cannot make a camera binding id in this engine version")


def add_sequence_track(seq, cls):
    # 5.2+ calls it add_track; older versions add_master_track.
    fn = getattr(seq, "add_track", None) or getattr(seq, "add_master_track")
    return fn(cls)


def build_sequence(opt, cam, lights):
    frames = int(opt["frames"])
    fps = int(opt["fps"])
    seq = get_or_create_sequence(frames, fps)

    cam_binding = seq.add_possessable(cam)
    cut_track = add_sequence_track(seq, unreal.MovieSceneCameraCutTrack)
    cut = cut_track.add_section()
    cut.set_range(0, frames)
    cut.set_camera_binding_id(binding_id(seq, cam_binding))

    # Flicker: each light's intensity is base * (1 + three layers of noise). The layers run at roughly
    # 0.6, 1.7 and 4.3 changes per second with strengths 18 %, 10 % and 6 %: slow swells, quicker wobble and a
    # little fast shimmer, which together read as firelight. Keys every 2 frames (15 per second) are plenty,
    # because the curve is smoothly interpolated between them.
    rng = random.Random(int(opt["seed"]))
    for light, base in lights:
        n1, n2, n3 = Noise1D(rng), Noise1D(rng), Noise1D(rng)
        try:
            comp_binding = seq.add_possessable(light.point_light_component)
            track = comp_binding.add_track(unreal.MovieSceneFloatTrack)
            track.set_property_name_and_path("Intensity", "Intensity")
            section = track.add_section()
            section.set_range(0, frames)
            channel = section.get_all_channels()[0]
            for f in range(0, frames + 1, 2):
                t = f / float(fps)
                k = 1.0 + 0.18 * n1(t * 0.6) + 0.10 * n2(t * 1.7) + 0.06 * n3(t * 4.3)
                channel.add_key(unreal.FrameNumber(f), base * k, 0.0, unreal.MovieSceneTimeUnit.DISPLAY_RATE)
        except Exception as e:  # noqa: BLE001
            warn("could not animate %s (%s); it will stay steady" % (light.get_actor_label(), e))

    unreal.EditorAssetLibrary.save_loaded_asset(seq)
    return seq


# ----------------------------------------------------------------------------------------------
# Rendering (Movie Render Queue)
# ----------------------------------------------------------------------------------------------
def configure_job(opt, job):
    cfg = job.get_configuration()

    out = cfg.find_or_add_setting_by_class(unreal.MoviePipelineOutputSetting)
    setp(out, "output_directory", unreal.DirectoryPath(opt["out_dir"]))
    setp(out, "file_name_format", "frame_{frame_number}")
    setp(out, "zero_pad_frame_numbers", 4)       # frame_0000.png: matches ffmpeg's frame_%04d.png
    setp(out, "output_resolution", unreal.IntPoint(int(opt["width"]), int(opt["height"])))
    setp(out, "override_existing_output", True)

    cfg.find_or_add_setting_by_class(unreal.MoviePipelineDeferredPassBase)          # the normal lit image
    cfg.find_or_add_setting_by_class(unreal.MoviePipelineImageSequenceOutput_PNG)

    aa = cfg.find_or_add_setting_by_class(unreal.MoviePipelineAntiAliasingSetting)
    setp(aa, "spatial_sample_count", int(opt["spatial_samples"]))
    setp(aa, "temporal_sample_count", int(opt["temporal_samples"]))
    # With several samples per frame, the samples themselves do the anti-aliasing; TSR/TAA would only smear them.
    setp(aa, "override_anti_aliasing", True)
    setp(aa, "anti_aliasing_method", unreal.AntiAliasingMethod.AAM_NONE)
    # Warm-up: tick the world this many frames before frame 0 so the gas simulation is already burning.
    warm = int(round(float(opt["warmup"]) * int(opt["fps"])))
    setp(aa, "engine_warm_up_count", warm)
    setp(aa, "use_camera_cut_for_warm_up", False)
    setp(aa, "render_warm_up_frames", True)
    setp(aa, "render_warm_up_count", 32)         # also warms Lumen's temporal caches so frame 0 is not noisy

    game = cfg.find_or_add_setting_by_class(unreal.MoviePipelineGameOverrideSetting)
    setp(game, "cinematic_quality_settings", True)
    setp(game, "use_lod_zero", True)

    cvars = cfg.find_or_add_setting_by_class(unreal.MoviePipelineConsoleVariableSetting)
    wanted = {
        "r.Lumen.ScreenProbeGather.ScreenTraces.HZBTraversal.FullResDepth": 1,
        "r.Lumen.Reflections.DownsampleFactor": 1,
        "r.Lumen.TranslucencyVolume.GridPixelSize": 16,   # finer GI on translucency (smoke): default 32 px
        "r.MotionBlurQuality": 4,
        "r.DepthOfFieldQuality": 4,
        "r.ScreenPercentage": 100,
    }
    for name, value in wanted.items():
        try:
            cvars.add_or_update_console_variable(name, float(value))
        except Exception as e:  # noqa: BLE001
            warn("could not add console variable %s (%s)" % (name, e))
            break


def render(opt, seq):
    os.makedirs(opt["out_dir"], exist_ok=True)
    mrq = unreal.get_editor_subsystem(unreal.MoviePipelineQueueSubsystem)
    queue = mrq.get_queue()
    queue.delete_all_jobs()
    job = queue.allocate_new_job(unreal.MoviePipelineExecutorJob)
    job.set_editor_property("job_name", "Fireplace")
    job.set_editor_property("sequence", unreal.SoftObjectPath(seq.get_path_name()))
    job.set_editor_property("map", unreal.SoftObjectPath(MAP_PATH + "." + MAP_PATH.rsplit("/", 1)[1]))
    configure_job(opt, job)

    # Rendering happens over many editor ticks AFTER this script returns, so keep Python (and the editor) alive
    # until the executor reports back.
    unreal.EditorPythonScripting.set_keep_python_script_alive(True)
    executor = mrq.render_queue_with_executor(unreal.MoviePipelinePIEExecutor)

    def finished(executor_, success):
        n = len([f for f in os.listdir(opt["out_dir"]) if f.startswith("frame_") and f.endswith(".png")])
        msg = "rendered %d frames" % n
        log("RENDERED " + msg + (" (success)" if success else " (FAILED)"))
        write_result(opt, bool(success), msg)
        unreal.EditorPythonScripting.set_keep_python_script_alive(False)
        unreal.SystemLibrary.quit_editor()

    executor.on_executor_finished_delegate.add_callable_unique(finished)
    KEEP_ALIVE.extend([executor, finished, job])
    log("render started: %d frames at %dx%d, %d temporal x %d spatial samples"
        % (int(opt["frames"]), int(opt["width"]), int(opt["height"]), int(opt["temporal_samples"]), int(opt["spatial_samples"])))


# ----------------------------------------------------------------------------------------------
# Main
# ----------------------------------------------------------------------------------------------
def build_scene(opt):
    log("building the scene in " + ROOT)
    open_fresh_level()
    # Emissive strength for embers and glowing cracks. Unreal emissive is roughly in nits, so 60 is ~15x the
    # 4-nit mid grey of EV100 5: clearly glowing, bright enough to light the hearth through Lumen.
    glow = 60.0
    build_room()
    build_logs(glow)
    build_fire(opt)
    lights = build_lights(opt)
    cam = build_camera()
    build_post_process(opt)
    seq = build_sequence(opt, cam, lights)
    unreal.get_editor_subsystem(unreal.LevelEditorSubsystem).save_current_level()
    unreal.EditorAssetLibrary.save_directory(ROOT, only_if_is_dirty=True, recursive=True)
    log("scene saved: " + MAP_PATH)
    return seq


def main():
    opt = load_settings()
    try:
        if opt["keep_scene"] and unreal.EditorAssetLibrary.does_asset_exist(MAP_PATH):
            log("keeping the existing scene (your edits are kept); updating only the sequence length")
            unreal.get_editor_subsystem(unreal.LevelEditorSubsystem).load_level(MAP_PATH)
            seq = unreal.EditorAssetLibrary.load_asset(ROOT + "/" + SEQ_NAME)
            seq.set_display_rate(unreal.FrameRate(int(opt["fps"]), 1))
            seq.set_playback_start(0)
            seq.set_playback_end(int(opt["frames"]))
            unreal.EditorAssetLibrary.save_loaded_asset(seq)
        else:
            seq = build_scene(opt)

        if opt["build_only"]:
            write_result(opt, True, "scene built (no render)")
            unreal.SystemLibrary.quit_editor()
            return
        render(opt, seq)
    except Exception as e:  # noqa: BLE001 - report every failure to the C# runner, then close the editor
        unreal.log_error("FIREPLACE: Error: " + traceback.format_exc())
        write_result(opt, False, str(e))
        try:
            unreal.EditorPythonScripting.set_keep_python_script_alive(False)
        except Exception:  # noqa: BLE001
            pass
        unreal.SystemLibrary.quit_editor()


main()
