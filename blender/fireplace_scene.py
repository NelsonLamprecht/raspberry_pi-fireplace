"""
Builds a photoreal-ish fireplace in Blender and renders it to PNG frames.

Run it headless (no window), for example:

    blender -b -P blender/fireplace_scene.py -- --out frames --frames 90 --res 960x540 --samples 32 --sim-res 96

Arguments after the "--" are ours (everything before it belongs to Blender):

    --out DIR         where the PNG frames go (frame_0001.png ...)               default ./frames
    --frames N        number of frames to RENDER                                  default 60
    --warmup SEC      seconds of simulation before the first rendered frame       default 4
    --fps N           frames per second                                           default 30
    --res WxH         image size in pixels                                        default 1280x720
    --samples N       Cycles samples per pixel (more = cleaner, slower)           default 48
    --sim-res N       fire simulation resolution (domain max; 64 quick, 192+ nice) default 96
    --cache DIR       where the fluid simulation cache is written                 default <out>/_cache
    --seed N          random seed for the wood/brick patterns                     default 7
    --blend FILE      also save the finished scene as a .blend (to open and tweak)
    --gpu             use the GPU for rendering when Blender finds one
    --setup-only      build the scene (and --blend) but do not bake or render
    --no-fire         leave the fire out: a fast preview of the room, wood and lighting

Everything is procedural (no image files), so there is nothing to download or license.
Written for Blender 4.x; it is tested with 4.0.
"""
import math
import os
import random
import sys
import warnings

import bpy
from mathutils import Vector


# ----------------------------------------------------------------------------------------------
# Command line
# ----------------------------------------------------------------------------------------------
def parse_args():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    opt = {
        "out": "frames", "frames": 60, "warmup": 4.0, "fps": 30, "res": (1280, 720),
        "samples": 48, "sim_res": 96, "cache": None, "seed": 7, "blend": None,
        "gpu": False, "setup_only": False, "no_fire": False,
    }
    i = 0
    while i < len(argv):
        a = argv[i]
        if a == "--gpu":
            opt["gpu"] = True
        elif a == "--setup-only":
            opt["setup_only"] = True
        elif a == "--no-fire":
            opt["no_fire"] = True
        else:
            v = argv[i + 1]
            i += 1
            key = a.lstrip("-").replace("-", "_")
            if key == "res":
                w, h = v.lower().split("x")
                opt["res"] = (int(w), int(h))
            elif key in ("frames", "fps", "samples", "sim_res", "seed"):
                opt[key] = int(v)
            elif key == "warmup":
                opt[key] = float(v)
            else:
                opt[key] = v
        i += 1
    opt["out"] = os.path.abspath(opt["out"])
    opt["cache"] = os.path.abspath(opt["cache"] or os.path.join(opt["out"], "_cache"))
    return opt


# ----------------------------------------------------------------------------------------------
# Small helpers for building shader node trees
# ----------------------------------------------------------------------------------------------
# Blender 5.0 and newer: materials and worlds always have a node tree, and the old "use_nodes" switch is on its
# way out (it warns "removed in Blender 6.0"). Older versions still need it switched on.
NEEDS_USE_NODES = bpy.app.version < (5, 0, 0)


def new_material(name):
    mat = bpy.data.materials.new(name)
    if NEEDS_USE_NODES:
        mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    return mat, nt


def principled(nt, base_color=(0.5, 0.5, 0.5, 1), roughness=0.6):
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Base Color"].default_value = base_color
    bsdf.inputs["Roughness"].default_value = roughness
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    return bsdf


def try_set(obj, attr, value):
    """Set obj.attr if this Blender version has it. Settings move between versions; skip quietly if missing."""
    try:
        setattr(obj, attr, value)
        return True
    except (AttributeError, TypeError):
        print("note: setting '{}' is not available in this Blender version; skipped".format(attr))
        return False


def set_input(node, names, value):
    """Set the first input that exists (socket names changed between Blender versions)."""
    for n in names:
        if n in node.inputs:
            node.inputs[n].default_value = value
            return True
    return False


def wall_mapping(nt, scale):
    """Coordinates for brick walls: the pattern runs along the wall (horizontal) and up (vertical).
    u = x on walls that face the camera (normal along Y), u = y on walls that face sideways (normal along X);
    v = z always. Works for any axis-aligned box, whatever its size."""
    pos = nt.nodes.new("ShaderNodeNewGeometry")
    sep_p = nt.nodes.new("ShaderNodeSeparateXYZ")
    sep_n = nt.nodes.new("ShaderNodeSeparateXYZ")
    nt.links.new(pos.outputs["Position"], sep_p.inputs["Vector"])
    nt.links.new(pos.outputs["Normal"], sep_n.inputs["Vector"])

    def math(op, a, b):
        node = nt.nodes.new("ShaderNodeMath")
        node.operation = op
        if isinstance(a, (int, float)):
            node.inputs[0].default_value = a
        else:
            nt.links.new(a, node.inputs[0])
        if isinstance(b, (int, float)):
            node.inputs[1].default_value = b
        else:
            nt.links.new(b, node.inputs[1])
        return node.outputs["Value"]

    ny = math("ABSOLUTE", sep_n.outputs["Y"], 0.0)
    nx = math("ABSOLUTE", sep_n.outputs["X"], 0.0)
    u = math("ADD", math("MULTIPLY", sep_p.outputs["X"], ny), math("MULTIPLY", sep_p.outputs["Y"], nx))
    comb = nt.nodes.new("ShaderNodeCombineXYZ")
    nt.links.new(u, comb.inputs["X"])
    nt.links.new(sep_p.outputs["Z"], comb.inputs["Y"])
    mapping = nt.nodes.new("ShaderNodeMapping")
    mapping.inputs["Scale"].default_value = (scale, scale, scale)
    nt.links.new(comb.outputs["Vector"], mapping.inputs["Vector"])
    return mapping


def tex_coord_mapping(nt, scale, world=False):
    """Texture coordinates. world=True uses real-world metres, so a brick is the same size on every wall
    no matter how the wall object was stretched. world=False uses the object's own space (good for logs)."""
    mapping = nt.nodes.new("ShaderNodeMapping")
    mapping.inputs["Scale"].default_value = (scale, scale, scale)
    if world:
        source = nt.nodes.new("ShaderNodeNewGeometry")
        nt.links.new(source.outputs["Position"], mapping.inputs["Vector"])
    else:
        source = nt.nodes.new("ShaderNodeTexCoord")
        nt.links.new(source.outputs["Object"], mapping.inputs["Vector"])
    return mapping


# ----------------------------------------------------------------------------------------------
# Materials (all procedural)
# ----------------------------------------------------------------------------------------------
def brick_material(seed):
    mat, nt = new_material("Brick")
    bsdf = principled(nt, roughness=0.85)
    mapping = wall_mapping(nt, 1.0)
    brick = nt.nodes.new("ShaderNodeTexBrick")
    brick.offset = 0.5                    # every other row shifted by half a brick (running bond)
    brick.squash = 1.0
    brick.inputs["Scale"].default_value = 1.0       # 1 = sizes below are in metres
    brick.inputs["Mortar Size"].default_value = 0.012
    brick.inputs["Mortar Smooth"].default_value = 0.1
    brick.inputs["Bias"].default_value = 0.0
    brick.inputs["Brick Width"].default_value = 0.22   # a real brick is about 215 x 65 mm
    brick.inputs["Row Height"].default_value = 0.075
    brick.inputs["Color1"].default_value = (0.36, 0.11, 0.07, 1)   # terracotta
    brick.inputs["Color2"].default_value = (0.22, 0.07, 0.05, 1)   # darker, sooty
    brick.inputs["Mortar"].default_value = (0.32, 0.30, 0.27, 1)
    nt.links.new(mapping.outputs["Vector"], brick.inputs["Vector"])
    # soot: large noise darkens the bricks irregularly
    noise = nt.nodes.new("ShaderNodeTexNoise")
    noise.inputs["Scale"].default_value = 1.6
    noise.inputs["Detail"].default_value = 8
    noise.noise_dimensions = "4D"          # the extra "W" input lets the seed pick a different pattern
    noise.inputs["W"].default_value = seed * 0.37
    nt.links.new(mapping.outputs["Vector"], noise.inputs["Vector"])
    ramp = nt.nodes.new("ShaderNodeValToRGB")
    ramp.color_ramp.elements[0].position = 0.35
    ramp.color_ramp.elements[0].color = (0.18, 0.18, 0.18, 1)
    ramp.color_ramp.elements[1].position = 0.7
    ramp.color_ramp.elements[1].color = (1, 1, 1, 1)
    nt.links.new(noise.outputs["Fac"], ramp.inputs["Fac"])
    mix = nt.nodes.new("ShaderNodeMix")
    mix.data_type = "RGBA"
    mix.blend_type = "MULTIPLY"
    mix.inputs["Factor"].default_value = 1.0
    nt.links.new(brick.outputs["Color"], mix.inputs["A"])
    nt.links.new(ramp.outputs["Color"], mix.inputs["B"])
    nt.links.new(mix.outputs["Result"], bsdf.inputs["Base Color"])
    # bump from the mortar lines
    bump = nt.nodes.new("ShaderNodeBump")
    bump.inputs["Strength"].default_value = 0.6
    nt.links.new(brick.outputs["Fac"], bump.inputs["Height"])
    nt.links.new(bump.outputs["Normal"], bsdf.inputs["Normal"])
    return mat


def stone_material():
    mat, nt = new_material("Stone")
    bsdf = principled(nt, roughness=0.55)
    mapping = tex_coord_mapping(nt, 1.0, world=True)
    noise = nt.nodes.new("ShaderNodeTexNoise")
    noise.inputs["Scale"].default_value = 9.0
    noise.inputs["Detail"].default_value = 10
    nt.links.new(mapping.outputs["Vector"], noise.inputs["Vector"])
    ramp = nt.nodes.new("ShaderNodeValToRGB")
    ramp.color_ramp.elements[0].color = (0.10, 0.095, 0.09, 1)
    ramp.color_ramp.elements[1].color = (0.32, 0.30, 0.28, 1)
    nt.links.new(noise.outputs["Fac"], ramp.inputs["Fac"])
    nt.links.new(ramp.outputs["Color"], bsdf.inputs["Base Color"])
    bump = nt.nodes.new("ShaderNodeBump")
    bump.inputs["Strength"].default_value = 0.25
    nt.links.new(noise.outputs["Fac"], bump.inputs["Height"])
    nt.links.new(bump.outputs["Normal"], bsdf.inputs["Normal"])
    return mat


def wood_material(name, seed, charred):
    """Bark with vertical grain, charring, and glowing cracks (the glow is real emission, so it lights the scene)."""
    mat, nt = new_material(name)
    bsdf = principled(nt, roughness=0.8)
    mapping = tex_coord_mapping(nt, 1.0)
    # stretched noise = long grooves along the log (the log's local Z axis is its length)
    stretch = nt.nodes.new("ShaderNodeMapping")
    stretch.inputs["Scale"].default_value = (7.0, 7.0, 1.2)
    nt.links.new(mapping.outputs["Vector"], stretch.inputs["Vector"])
    grain = nt.nodes.new("ShaderNodeTexNoise")
    grain.noise_dimensions = "4D"          # 4D noise has the extra "W" input that the seed uses
    grain.inputs["Scale"].default_value = 3.0
    grain.inputs["Detail"].default_value = 12
    grain.inputs["Roughness"].default_value = 0.65
    grain.inputs["W"].default_value = seed * 1.3
    nt.links.new(stretch.outputs["Vector"], grain.inputs["Vector"])
    cols = nt.nodes.new("ShaderNodeValToRGB")
    cols.color_ramp.elements[0].color = (0.03, 0.02, 0.014, 1) if charred else (0.11, 0.06, 0.03, 1)
    cols.color_ramp.elements[1].color = (0.2, 0.12, 0.06, 1) if charred else (0.42, 0.25, 0.12, 1)
    nt.links.new(grain.outputs["Fac"], cols.inputs["Fac"])
    nt.links.new(cols.outputs["Color"], bsdf.inputs["Base Color"])
    bump = nt.nodes.new("ShaderNodeBump")
    bump.inputs["Strength"].default_value = 0.25
    bump.inputs["Distance"].default_value = 0.004
    nt.links.new(grain.outputs["Fac"], bump.inputs["Height"])
    nt.links.new(bump.outputs["Normal"], bsdf.inputs["Normal"])
    # glowing cracks: thin iso-lines of a second noise, hot colour, strong emission
    crack = nt.nodes.new("ShaderNodeTexNoise")
    crack.noise_dimensions = "4D"
    crack.inputs["Scale"].default_value = 2.2
    crack.inputs["Detail"].default_value = 6
    crack.inputs["W"].default_value = seed * 0.71
    nt.links.new(stretch.outputs["Vector"], crack.inputs["Vector"])
    thin = nt.nodes.new("ShaderNodeValToRGB")
    thin.color_ramp.elements[0].position = 0.492     # a narrow band around 0.5 = a thin line
    thin.color_ramp.elements[0].color = (0, 0, 0, 1)
    thin.color_ramp.elements[1].position = 0.5
    thin.color_ramp.elements[1].color = (1, 1, 1, 1)
    e2 = thin.color_ramp.elements.new(0.508)
    e2.color = (0, 0, 0, 1)
    nt.links.new(crack.outputs["Fac"], thin.inputs["Fac"])
    heat = nt.nodes.new("ShaderNodeBlackbody")
    heat.inputs["Temperature"].default_value = 1500.0     # kelvin: deep orange glow
    nt.links.new(heat.outputs["Color"], bsdf.inputs["Emission Color"])
    glow_amount = nt.nodes.new("ShaderNodeMath")
    glow_amount.operation = "MULTIPLY"
    glow_amount.inputs[1].default_value = 2.5 if charred else 1.0
    nt.links.new(thin.outputs["Color"], glow_amount.inputs[0])
    nt.links.new(glow_amount.outputs["Value"], bsdf.inputs["Emission Strength"])
    return mat


# ----------------------------------------------------------------------------------------------
# Scene building
# ----------------------------------------------------------------------------------------------
def add_box(name, size, location, material):
    bpy.ops.mesh.primitive_cube_add(size=1, location=location)
    obj = bpy.context.active_object
    obj.name = name
    obj.scale = size
    obj.data.materials.append(material)
    return obj


def add_log(name, start, end, radius, material, rng):
    start, end = Vector(start), Vector(end)
    direction = end - start
    length = direction.length
    bpy.ops.mesh.primitive_cylinder_add(vertices=48, radius=radius, depth=length,
                                        location=(start + end) / 2)
    obj = bpy.context.active_object
    obj.name = name
    obj.rotation_euler = direction.to_track_quat("Z", "Y").to_euler()
    obj.data.materials.append(material)
    bpy.ops.object.shade_smooth()
    # Add a little surface roughness: subdivide, then push the surface in and out with a cloud texture so the
    # silhouette is not a perfect pipe. midlevel 0.5 means "no net shift", so the log keeps its size.
    obj.modifiers.new("Smooth", "SUBSURF").levels = 1
    tex = bpy.data.textures.new(name + "_tex", "CLOUDS")
    tex.noise_scale = 0.08
    disp = obj.modifiers.new("Rough", "DISPLACE")
    disp.texture = tex
    disp.texture_coords = "OBJECT"
    disp.mid_level = 0.5
    disp.strength = 0.012
    return obj


def build_room(opt, rng):
    brick = brick_material(opt["seed"])
    stone = stone_material()
    dark_wood = new_material("Mantel")
    bsdf = principled(dark_wood[1], base_color=(0.09, 0.05, 0.025, 1), roughness=0.5)

    # The firebox: a hearth floor, back wall, two side walls and a top, open towards the camera (-Y).
    width, depth, height = 1.5, 0.7, 1.0
    add_box("Hearth", (3.6, 1.9, 0.12), (0, -0.25, -0.06), stone)
    add_box("BackWall", (3.6, 0.1, 2.6), (0, depth, 1.3), brick)
    add_box("SideL", (0.1, depth + 0.1, 1.9), (-width / 2 - 0.05, depth / 2, 0.95), brick)
    add_box("SideR", (0.1, depth + 0.1, 1.9), (width / 2 + 0.05, depth / 2, 0.95), brick)
    add_box("Lintel", (width + 0.4, depth + 0.1, 0.12), (0, depth / 2, height + 0.06), stone)
    # Surround: bricks around the opening, mantel shelf above.
    add_box("SurroundL", (0.9, 0.35, 1.9), (-width / 2 - 0.55, -0.05, 0.95), brick)
    add_box("SurroundR", (0.9, 0.35, 1.9), (width / 2 + 0.55, -0.05, 0.95), brick)
    add_box("Above", (width + 2.0, 0.35, 0.9), (0, -0.05, height + 0.57), brick)
    add_box("Mantel", (width + 2.3, 0.5, 0.1), (0, -0.12, height + 1.07), dark_wood[0])
    return width, depth, height


def build_logs(opt, rng):
    bark = wood_material("BarkA", opt["seed"], charred=False)
    char = wood_material("BarkB", opt["seed"] + 5, charred=True)
    r = 0.105     # log radius in metres (about 21 cm thick: a real fireplace log)
    logs = [
        add_log("LogFrontL", (-0.62, 0.05, r), (0.12, 0.13, r), r, char, rng),
        add_log("LogFrontR", (-0.08, 0.24, r), (0.62, 0.17, r), r * 0.95, bark, rng),
        add_log("LogTop", (-0.42, 0.15, r * 2.35), (0.44, 0.21, r * 2.35), r * 0.9, char, rng),
        add_log("LogBack", (-0.52, 0.45, r), (0.52, 0.43, r), r, bark, rng),
    ]
    # glowing ember bed under the logs
    bpy.ops.mesh.primitive_plane_add(size=1, location=(0, 0.22, 0.012))
    bed = bpy.context.active_object
    bed.name = "EmberBed"
    bed.scale = (1.1, 0.55, 1)
    mat, nt = new_material("Embers")
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    bsdf.inputs["Base Color"].default_value = (0.02, 0.012, 0.01, 1)
    coord = nt.nodes.new("ShaderNodeTexCoord")
    noise = nt.nodes.new("ShaderNodeTexNoise")
    noise.inputs["Scale"].default_value = 38.0
    noise.inputs["Detail"].default_value = 6
    nt.links.new(coord.outputs["Object"], noise.inputs["Vector"])
    ramp = nt.nodes.new("ShaderNodeValToRGB")
    ramp.color_ramp.elements[0].position = 0.5
    ramp.color_ramp.elements[1].position = 0.75
    nt.links.new(noise.outputs["Fac"], ramp.inputs["Fac"])
    heat = nt.nodes.new("ShaderNodeBlackbody")
    heat.inputs["Temperature"].default_value = 1350.0
    nt.links.new(heat.outputs["Color"], bsdf.inputs["Emission Color"])
    mul = nt.nodes.new("ShaderNodeMath")
    mul.operation = "MULTIPLY"
    mul.inputs[1].default_value = 5.0
    nt.links.new(ramp.outputs["Color"], mul.inputs[0])
    nt.links.new(mul.outputs["Value"], bsdf.inputs["Emission Strength"])
    bed.data.materials.append(mat)
    return logs


def build_fire(opt):
    """Fluid flow (fire + smoke) emitted from a flat shape resting on the logs, inside a gas domain."""
    # Emitter: a flat, slightly bumpy disc just above the logs.
    bpy.ops.mesh.primitive_uv_sphere_add(radius=1, location=(0, 0.2, 0.19), segments=24, ring_count=12)
    emitter = bpy.context.active_object
    emitter.name = "FireSource"
    emitter.scale = (0.5, 0.2, 0.06)
    emitter.display_type = "WIRE"
    bpy.ops.object.modifier_add(type="FLUID")
    emitter.modifiers["Fluid"].fluid_type = "FLOW"
    flow = emitter.modifiers["Fluid"].flow_settings
    flow.flow_type = "BOTH"            # fire AND smoke
    flow.flow_behavior = "INFLOW"      # keeps burning for the whole clip
    flow.flow_source = "MESH"
    flow.surface_distance = 0.25       # thickness of the burning shell
    flow.fuel_amount = 1.0
    flow.temperature = 1.4             # hotter = taller, brighter flame
    flow.density = 0.9
    flow.use_initial_velocity = True
    flow.volume_density = 0.0

    # Domain: the box in which the gas is simulated.
    bpy.ops.mesh.primitive_cube_add(size=1, location=(0, 0.25, 0.55))
    domain = bpy.context.active_object
    domain.name = "FireDomain"
    domain.scale = (1.2, 0.6, 1.1)
    bpy.ops.object.modifier_add(type="FLUID")
    domain.modifiers["Fluid"].fluid_type = "DOMAIN"
    d = domain.modifiers["Fluid"].domain_settings
    d.domain_type = "GAS"
    d.resolution_max = opt["sim_res"]
    d.use_adaptive_domain = True
    d.use_noise = True                 # adds fine, high-resolution detail to the base simulation
    d.noise_scale = 2
    d.burning_rate = 0.85              # how fast fuel burns: higher = shorter, brighter flames
    d.flame_smoke = 0.5
    d.flame_vorticity = 0.9            # extra swirl in the flame
    d.vorticity = 0.35
    d.use_dissolve_smoke = True
    d.dissolve_speed = 18
    d.use_collision_border_front = False
    d.cache_type = "ALL"
    d.cache_directory = opt["cache"]
    d.cache_frame_start = 1
    d.cache_frame_end = int(opt["warmup"] * opt["fps"]) + opt["frames"]
    d.cache_data_format = "OPENVDB" if hasattr(d, "cache_data_format") else d.cache_data_format

    # Domain shader: smoke absorbs, flame emits with a black-body colour ramp.
    mat, nt = new_material("FireVolume")
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    vol = nt.nodes.new("ShaderNodeVolumePrincipled")
    nt.links.new(vol.outputs["Volume"], out.inputs["Volume"])
    set_input(vol, ["Density"], 0.0)
    vol.inputs["Density Attribute"].default_value = "density"
    # emission: strength from the "flame" attribute, colour from "temperature" via blackbody
    vol.inputs["Emission Strength"].default_value = 0.0
    set_input(vol, ["Blackbody Intensity"], 2.6)
    vol.inputs["Temperature Attribute"].default_value = "temperature"
    set_input(vol, ["Temperature"], 1000.0)
    flame = nt.nodes.new("ShaderNodeAttribute")
    flame.attribute_name = "flame"
    scale = nt.nodes.new("ShaderNodeMath")
    scale.operation = "MULTIPLY"
    scale.inputs[1].default_value = 14.0
    nt.links.new(flame.outputs["Fac"], scale.inputs[0])
    nt.links.new(scale.outputs["Value"], vol.inputs["Emission Strength"])
    # tint so smoke looks faintly grey-brown rather than pure black
    set_input(vol, ["Color"], (0.1, 0.09, 0.08, 1))
    domain.data.materials.append(mat)
    return domain, emitter


def add_lights_camera(opt):
    # Practical light: a warm area light inside the firebox that FLICKERS (noise modifier on the strength).
    # It stands in for the light that the fire throws on the room; the real emission of the volume adds to it.
    bpy.ops.object.light_add(type="POINT", location=(0, -0.05, 0.35))
    light = bpy.context.active_object
    light.name = "FireLight"
    light.data.color = (1.0, 0.45, 0.16)
    light.data.energy = 90.0
    light.data.shadow_soft_size = 0.25
    # Flicker: a driver (a tiny formula evaluated every frame) adds up three sine waves of different speeds.
    # The mix never quite repeats within a clip, which reads as the random wobble of firelight.
    # (A driver works the same in every Blender version, unlike editing animation curves.)
    driver = light.data.driver_add("energy").driver
    driver.type = "SCRIPTED"
    driver.expression = "90 + 18*sin(frame*0.61) + 14*sin(frame*1.57 + 2.0) + 9*sin(frame*3.9 + 1.0)"
    # gentle cool fill so the room is not pitch black
    bpy.ops.object.light_add(type="AREA", location=(0, -3, 2.4))
    fill = bpy.context.active_object
    fill.name = "Fill"
    fill.data.energy = 40.0
    fill.data.color = (0.55, 0.65, 1.0)
    fill.data.size = 3.0
    fill.rotation_euler = (math.radians(60), 0, 0)

    bpy.ops.object.camera_add(location=(0, -3.1, 0.95))
    cam = bpy.context.active_object
    cam.name = "Camera"
    target = Vector((0, 0.2, 0.62))
    cam.rotation_euler = (target - cam.location).to_track_quat("-Z", "Y").to_euler()
    cam.data.lens = 32.0                 # mm: slightly wide, like a TV-friendly framing
    cam.data.sensor_width = 36.0
    cam.data.dof.use_dof = True
    cam.data.dof.focus_distance = (target - cam.location).length
    cam.data.dof.aperture_fstop = 5.6    # slight background softness
    bpy.context.scene.camera = cam


def configure_render(opt):
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.samples = opt["samples"]
    scene.cycles.use_denoising = True
    try_set(scene.cycles, "volume_bounces", 1)
    try_set(scene.cycles, "volume_step_rate", 1.0)
    try_set(scene.cycles, "volume_max_steps", 512)
    try_set(scene.cycles, "max_bounces", 6)
    try_set(scene.cycles, "caustics_reflective", False)
    try_set(scene.cycles, "caustics_refractive", False)
    try_set(scene.cycles, "use_adaptive_sampling", True)
    scene.render.use_motion_blur = True
    if not try_set(scene.render, "motion_blur_position", "CENTER"):
        try_set(scene.cycles, "motion_blur_position", "CENTER")
    if opt["gpu"]:
        prefs = bpy.context.preferences.addons["cycles"].preferences
        for kind in ("OPTIX", "CUDA", "HIP", "METAL", "ONEAPI"):
            try:
                prefs.compute_device_type = kind
                prefs.get_devices()
                if any(dev.type == kind for dev in prefs.devices):
                    for dev in prefs.devices:
                        dev.use = True
                    scene.cycles.device = "GPU"
                    print("Using GPU:", kind)
                    break
            except Exception:
                continue
    scene.render.resolution_x, scene.render.resolution_y = opt["res"]
    scene.render.resolution_percentage = 100
    scene.render.fps = opt["fps"]
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_depth = "8"
    # A "filmic" view transform lets bright flame cores roll off towards white instead of clipping.
    for t in ("AgX", "Filmic"):
        try:
            scene.view_settings.view_transform = t
            break
        except TypeError:
            continue
    try:
        scene.view_settings.look = "AgX - Punchy" if scene.view_settings.view_transform == "AgX" else "None"
    except TypeError:
        pass
    scene.view_settings.exposure = -0.3
    # world: almost black room, so the fire provides the light
    world = bpy.data.worlds.new("World")
    if NEEDS_USE_NODES:
        world.use_nodes = True
    world.node_tree.nodes["Background"].inputs["Color"].default_value = (0.004, 0.004, 0.006, 1)
    scene.world = world
    try:
        add_glow(scene)
    except Exception as exc:  # the compositor API differs a lot between versions; the glow is optional
        print("note: skipped the flame glow ({}: {})".format(type(exc).__name__, exc))


def add_glow(scene):
    """Glow around bright flames (compositor 'fog glow')."""
    if not NEEDS_USE_NODES:                                        # Blender 5.x
        # Blender 5.3 still uses scene.compositing_node_group but warns that it will be removed in 6.0 and
        # offers no replacement yet. We keep it (the whole glow step is optional, see the caller's try/except)
        # and silence just that one warning so the console stays readable.
        warnings.filterwarnings("ignore", message=".*compositing_node_group.*", category=DeprecationWarning)
        tree = bpy.data.node_groups.new("Compositor", "CompositorNodeTree")
        scene.compositing_node_group = tree
        tree.interface.new_socket("Image", in_out="OUTPUT", socket_type="NodeSocketColor")
        out = tree.nodes.new("NodeGroupOutput")
        rl = tree.nodes.new("CompositorNodeRLayers")
        glare = tree.nodes.new("CompositorNodeGlare")
        tree.links.new(rl.outputs["Image"], glare.inputs["Image"])
        tree.links.new(glare.outputs["Image"], out.inputs[0])
    else:                                                          # Blender 4.x
        scene.use_nodes = True
        tree = scene.node_tree
        tree.nodes.clear()
        rl = tree.nodes.new("CompositorNodeRLayers")
        glare = tree.nodes.new("CompositorNodeGlare")
        comp = tree.nodes.new("CompositorNodeComposite")
        tree.links.new(rl.outputs["Image"], glare.inputs["Image"])
        tree.links.new(glare.outputs["Image"], comp.inputs["Image"])
    if "Type" in glare.inputs:
        # Blender 5.x: the glare settings became node inputs (the type is a menu input).
        for name, value in (("Type", "Fog Glow"), ("Quality", "High"), ("Threshold", 1.0), ("Strength", 0.4)):
            try:
                glare.inputs[name].default_value = value
            except (KeyError, TypeError):
                print("note: glare input '{}' could not be set; skipped".format(name))
    else:
        # Blender 4.x: they are properties on the node.
        try_set(glare, "glare_type", "FOG_GLOW")
        try_set(glare, "quality", "HIGH")
        try_set(glare, "threshold", 1.0)
        try_set(glare, "mix", -0.6)


def main():
    opt = parse_args()
    random.seed(opt["seed"])
    rng = random.Random(opt["seed"])
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.frame_start = 1
    warm = int(opt["warmup"] * opt["fps"])
    scene.frame_end = warm + opt["frames"]

    build_room(opt, rng)
    build_logs(opt, rng)
    add_lights_camera(opt)
    configure_render(opt)
    domain = None
    if not opt["no_fire"]:
        domain, _ = build_fire(opt)     # last: the first scene update after this starts the fluid engine

    os.makedirs(opt["out"], exist_ok=True)
    os.makedirs(opt["cache"], exist_ok=True)
    if opt["blend"]:
        bpy.ops.wm.save_as_mainfile(filepath=os.path.abspath(opt["blend"]))
        print("Saved", opt["blend"])
    if opt["setup_only"]:
        return

    # 1) Simulate the whole thing once (the "bake"), warm-up included, and keep the cache on disk.
    if domain is not None:
        print("Baking fire simulation ({} frames)...".format(scene.frame_end))
        bpy.context.view_layer.objects.active = domain
        domain.select_set(True)
        bpy.ops.fluid.bake_data()

    # 2) Render only the frames after the warm-up, numbered from 1.
    for i in range(opt["frames"]):
        scene.frame_set(warm + 1 + i)
        scene.render.filepath = os.path.join(opt["out"], "frame_{:04d}.png".format(i + 1))
        try:
            bpy.ops.render.render(write_still=True)
        except RuntimeError as exc:
            # Some distro builds of Blender ship without the denoiser. Carry on without it (noisier frames).
            if "enoise" not in str(exc):
                raise
            print("note: this Blender has no denoiser; rendering without it (use more --samples)")
            scene.cycles.use_denoising = False
            bpy.ops.render.render(write_still=True)
        print("RENDERED", i + 1, "/", opt["frames"], flush=True)


main()
