import * as THREE from '../lib/three/three.module.min.js';

// Half extents on a plane one unit from the origin, in the emitter's local axes.
const softboxes = [
    { axis: [1, 0, 1], aimAtBoard: true, up: [0, 1, 0], halfSize: [0.16, 0.09], radiance: [6.0, 5.65, 5.2], intensity: 1.55 },
    { axis: [1, 0.2, 0.35], halfSize: [0.14, 0.66], radiance: [2.1, 2.55, 3.1], intensity: 0.15 },
    { axis: [0.85, -0.55, -1], halfSize: [0.14, 0.08], radiance: [3.7, 3.8, 4.0], intensity: 1.45 }
];

// Only the room supplies indirect lighting. The emitters contribute through
// the direct lighting pass, where each one has its own visibility and shadow.
export function studioEnvironment(renderer) {
    const studio = new THREE.Scene();
    const shell = new THREE.Mesh(new THREE.BoxGeometry(10, 10, 10), new THREE.ShaderMaterial({
        side: THREE.BackSide,
        vertexShader: 'varying vec3 direction; void main(){ direction = position; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
        fragmentShader: `
            varying vec3 direction;
            void main() {
                vec3 d = normalize(direction);
                float sweep = smoothstep(-0.32, 0.68, dot(d.xy, vec2(-0.46, 0.89)));
                vec3 room = mix(vec3(0.055, 0.072, 0.095), vec3(0.39, 0.43, 0.47), sweep);
                gl_FragColor = vec4(room, 1.0);
            }`
    }));
    studio.add(shell);
    const generator = new THREE.PMREMGenerator(renderer);
    try {
        return generator.fromScene(studio, 0.025);
    } finally {
        generator.dispose();
        shell.material.dispose();
        shell.geometry.dispose();
    }
}

export function studioLights(scene) {
    return softboxes.map(({ axis, radiance, intensity }) => {
        const color = new THREE.Color(...radiance).multiplyScalar(1 / Math.max(...radiance));
        const light = new THREE.DirectionalLight(color, intensity);
        light.position.fromArray(axis).normalize();
        scene.add(light, light.target);
        return light;
    });
}

export function fitStudioShadows(lights, bounds, boardBounds, castShadows) {
    const assemblyCenter = bounds.getCenter(new THREE.Vector3());
    const boardCenter = boardBounds.getCenter(new THREE.Vector3());
    const dimensions = bounds.getSize(new THREE.Vector3());
    return lights.map((light, i) => {
        const axis = new THREE.Vector3(...softboxes[i].axis).normalize();
        const center = softboxes[i].aimAtBoard ? boardCenter : assemblyCenter;
        const span = Math.max(0.01, dimensions.length() + 2 * center.distanceTo(assemblyCenter));
        light.position.copy(center).addScaledVector(axis, span);
        light.target.position.copy(center);
        light.castShadow = castShadows;
        light.shadow.mapSize.set(2048, 2048);
        light.shadow.normalBias = span / 3500;
        light.shadow.bias = -0.00005;
        const camera = light.shadow.camera;
        camera.up.fromArray(softboxes[i].up ?? [0, 0, 1]);
        Object.assign(camera, { left: -span / 2, right: span / 2, bottom: -span / 2, top: span / 2,
            near: span * 0.25, far: span * 1.75 });
        camera.updateProjectionMatrix();
        const depthRange = camera.far - camera.near;
        const [width, height] = softboxes[i].halfSize;
        // Orthographic projection: emitter half extent times blocker-to-receiver distance
        // gives the penumbra half width. Limit the search to the assembly's depth along the ray.
        const maxGap = Math.min(span, dimensions.z / Math.abs(axis.z));
        return new THREE.Vector4(width * depthRange / span, height * depthRange / span, maxGap / depthRange, depthRange);
    });
}

export function applyStudioShadows(material, footprints) {
    const previous = material.onBeforeCompile;
    const key = material.customProgramCacheKey();
    material.customProgramCacheKey = () => key + '/pcb-shadows';
    material.onBeforeCompile = function(shader, context) {
        previous.call(this, shader, context);
        shader.uniforms.studioFootprints = footprints;
        shader.fragmentShader = shader.fragmentShader
            .replace('#include <shadowmap_pars_fragment>', '#include <shadowmap_pars_fragment>\n' + studioShadowSampling)
            .replace('#include <lights_fragment_begin>', THREE.ShaderChunk.lights_fragment_begin.replace(
                'getShadow( directionalShadowMap[ i ],', 'studioShadow( studioFootprints[ i ], directionalShadowMap[ i ],'));
    };
}

// Each tile stores the highest top and deepest bottom in its footprint. An
// averaged depth mip cannot rule out an intersection with a narrow pin.
const heightTileSize = 8;
const coarseTileSize = heightTileSize * heightTileSize;

function captureTileBounds(renderer, top, bottom) {
    const options = {
        format: THREE.RGBAFormat, type: top.texture.type, depthBuffer: false,
        minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter
    };
    const w = Math.ceil(top.width / heightTileSize), h = Math.ceil(top.height / heightTileSize);
    const fine = new THREE.WebGLRenderTarget(w, h, options);
    // Pack both levels in one sampler. Only the final atlas survives the capture.
    const atlas = new THREE.WebGLRenderTarget(w, h + Math.ceil(h / heightTileSize), options);
    const geometry = new THREE.PlaneGeometry(2, 2);
    const material = new THREE.ShaderMaterial({
        depthTest: false, depthWrite: false,
        uniforms: { upper: { value: top.texture }, lower: { value: bottom.texture }, packAtlas: { value: false } },
        vertexShader: 'void main() { gl_Position = vec4(position.xy, 0.0, 1.0); }',
        fragmentShader: `
            uniform sampler2D upper, lower;
            uniform bool packAtlas;
            void main() {
                ivec2 size = textureSize(upper, 0);
                ivec2 tile = ivec2(gl_FragCoord.xy);
                if (packAtlas) {
                    if (tile.y < size.y) {
                        gl_FragColor = texelFetch(upper, tile, 0);
                        return;
                    }
                    tile.y -= size.y;
                    if (tile.x * ${heightTileSize} >= size.x) discard;
                }
                ivec2 base = tile * ${heightTileSize};
                vec4 bounds = vec4(0.0, 0.0, 1.0, 1.0);
                for (int y = 0; y < ${heightTileSize}; ++y) {
                    for (int x = 0; x < ${heightTileSize}; ++x) {
                        ivec2 p = min(base + ivec2(x, y), size - 1);
                        vec4 sampleBounds = texelFetch(upper, p, 0);
                        if (!packAtlas) {
                            float lowerDepth = texelFetch(lower, ivec2(size.x - 1 - p.x, p.y), 0).r;
                            sampleBounds = vec4(sampleBounds.r, lowerDepth, sampleBounds.r, lowerDepth);
                        }
                        bounds.rg = max(bounds.rg, sampleBounds.rg);
                        bounds.ba = min(bounds.ba, sampleBounds.ba);
                    }
                }
                gl_FragColor = bounds;
            }`
    });
    try {
        const quad = new THREE.Mesh(geometry, material);
        quad.frustumCulled = false;
        const camera = new THREE.Camera();
        renderer.setRenderTarget(fine);
        renderer.render(quad, camera);
        material.uniforms.upper.value = fine.texture;
        material.uniforms.packAtlas.value = true;
        renderer.setRenderTarget(atlas);
        renderer.render(quad, camera);
        return atlas;
    } catch (error) {
        atlas.dispose();
        throw error;
    } finally {
        fine.dispose();
        geometry.dispose();
        material.dispose();
    }
}

// The assembled PCB is static. Capture its outermost opaque surfaces from each
// side once. World-space lookups keep contacts stable while orbiting or zooming.
export function applyBoardOcclusion(renderer, assembly, bounds) {
    const size = bounds.getSize(new THREE.Vector3());
    const center = bounds.getCenter(new THREE.Vector3());
    const padding = 4; // millimetres, also leaves a clear border for edge samples
    const width = size.x + 2 * padding, height = size.y + 2 * padding;
    const maxZ = bounds.max.z + 0.1, minZ = bounds.min.z - 0.1;
    const pixelsPerMm = Math.min(24, renderer.capabilities.maxTextureSize / Math.max(width, height), 2048 / Math.max(width, height));
    const w = Math.max(1, Math.ceil(width * pixelsPerMm)), h = Math.max(1, Math.ceil(height * pixelsPerMm));
    const floatHeights = renderer.extensions.has('EXT_color_buffer_float');
    const depth = new THREE.ShaderMaterial({
        side: THREE.DoubleSide,
        vertexShader: 'void main(){ gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
        fragmentShader: 'void main(){ gl_FragColor = vec4(1.0 - gl_FragCoord.z, 0.0, 0.0, 1.0); }'
    });
    const skip = new THREE.MeshDepthMaterial({ visible: false });
    const originals = new Map();
    const materials = new Set();
    function depthMaterial(material) {
        materials.add(material);
        return material.visible && material.opacity >= 0.95 ? depth : skip;
    }
    function capture(bottom) {
        const target = new THREE.WebGLRenderTarget(w, h, {
            format: THREE.RedFormat, type: floatHeights ? THREE.HalfFloatType : THREE.UnsignedByteType,
            generateMipmaps: true, minFilter: THREE.LinearMipmapLinearFilter
        });
        const camera = new THREE.OrthographicCamera(-width / 2, width / 2, height / 2, -height / 2, 1, 1 + maxZ - minZ);
        camera.position.set(center.x, center.y, bottom ? minZ - 1 : maxZ + 1);
        camera.lookAt(center);
        try {
            renderer.setRenderTarget(target);
            renderer.render(assembly, camera);
            return target;
        } catch (error) {
            target.dispose();
            throw error;
        }
    }
    const previousTarget = renderer.getRenderTarget();
    const clearColor = renderer.getClearColor(new THREE.Color());
    const clearAlpha = renderer.getClearAlpha();
    let top, bottom, tiles;
    try {
        assembly.traverse(object => {
            if (!object.isMesh) return;
            originals.set(object, object.material);
            object.material = Array.isArray(object.material) ? object.material.map(depthMaterial) : depthMaterial(object.material);
        });
        renderer.setClearColor(0x000000, 0);
        top = capture(false);
        bottom = capture(true);
        tiles = captureTileBounds(renderer, top, bottom);
    } catch (error) {
        top?.dispose();
        bottom?.dispose();
        throw error;
    } finally {
        renderer.setClearColor(clearColor, clearAlpha);
        renderer.setRenderTarget(previousTarget);
        for (const [object, material] of originals) object.material = material;
        depth.dispose();
        skip.dispose();
    }
    const strength = { value: 0 };
    const uniforms = {
        pcbOcclusionStrength: strength,
        pcbDepthTop: { value: top.texture }, pcbDepthBottom: { value: bottom.texture },
        pcbDepthTiles: { value: tiles.texture },
        pcbFootprint: { value: new THREE.Vector4(center.x, center.y, 1 / width, 1 / height) },
        pcbLevels: { value: new THREE.Vector2(minZ, maxZ) },
        pcbBias: { value: Math.max(0.045, 0.75 / pixelsPerMm, floatHeights ? 0 : (maxZ - minZ) / 255) },
        pcbPixelsPerMm: { value: pixelsPerMm }
    };
    function apply(material) {
        // Extend the board's normal-map shader as well as standard STEP materials.
        const previous = material.onBeforeCompile;
        const key = material.customProgramCacheKey();
        material.customProgramCacheKey = () => key + '/pcb-occlusion';
        material.onBeforeCompile = function(shader, context) {
            previous.call(this, shader, context);
            Object.assign(shader.uniforms, uniforms);
            shader.vertexShader = 'varying vec3 pcbPosition;\n' + shader.vertexShader.replace(
                '#include <worldpos_vertex>', '#include <worldpos_vertex>\npcbPosition = (modelMatrix * vec4(transformed, 1.0)).xyz;');
            shader.fragmentShader = shader.fragmentShader.replace('#include <common>', '#include <common>\n' + occlusionSampling)
                .replace('#include <aomap_fragment>', '#include <aomap_fragment>\n' + indirectOcclusion);
        };
        material.needsUpdate = true;
    }
    for (const material of materials) apply(material);
    return { strength, apply, textures: [top.texture, bottom.texture, tiles.texture],
        dispose() { top.dispose(); bottom.dispose(); tiles.dispose(); } };
}

// Percentage-closer soft shadows in an orthographic light camera. All offsets
// live in light space, so the sample pattern stays on the board while orbiting.
const studioShadowSampling = `
    #if defined(USE_SHADOWMAP) && NUM_DIR_LIGHT_SHADOWS > 0
    uniform vec4 studioFootprints[NUM_DIR_LIGHT_SHADOWS];
    vec2 emitterSample(int i) {
        return 2.0 * fract(0.5 + float(i) * vec2(0.754877666, 0.569840296)) - 1.0;
    }
    float blockerGap(sampler2D depths, vec2 uv, vec3 receiver, vec2 slope, vec2 mapSize) {
        if (any(lessThan(uv, vec2(0.0))) || any(greaterThanEqual(uv, vec2(1.0)))) return 0.0;
        vec2 texel = floor(uv * mapSize);
        float depth = unpackRGBAToDepth(texelFetch(depths, ivec2(texel), 0));
        // Compare at this texel's centre on the receiver plane. Otherwise an
        // oblique, perfectly flat board can count itself as a nearby blocker.
        vec2 delta = (texel + 0.5) / mapSize - receiver.xy;
        return receiver.z + dot(slope, delta) - depth;
    }
    float studioShadow(vec4 footprint, sampler2D depths, vec2 mapSize, float intensity,
                       float bias, float unusedRadius, vec4 projected) {
        vec3 receiver = projected.xyz / projected.w;
        vec3 plane = cross(dFdx(receiver), dFdy(receiver));
        vec2 slope = abs(plane.z) > 1e-12 ? -plane.xy / plane.z : vec2(0.0);
        if (any(lessThan(receiver, vec3(0.0))) || any(greaterThan(receiver, vec3(1.0)))) return 1.0;
        receiver.z += bias;
        vec2 texel = 1.0 / mapSize;
        vec2 search = footprint.xy * footprint.z;
        float sum = 0.0, count = 0.0;
        float localSum = 0.0, localCount = 0.0;
        for (int i = 0; i < 24; ++i) {
            // Probe the immediate neighbourhood independently of the assembly's height.
            vec2 offset = emitterSample(i) * (i < 8 ? min(search, 2.0 * texel) : search);
            float gap = blockerGap(depths, receiver.xy + offset, receiver, slope, mapSize);
            if (gap > 0.0) {
                gap = min(gap, footprint.z);
                sum += gap;
                count += 1.0;
                if (i < 8) { localSum += gap; localCount += 1.0; }
            }
        }
        if (count == 0.0) return 1.0;
        float gap = sum / count;
        float localGap = localCount > 0.0 ? min(gap, localSum / localCount) : gap;
        // Keep the contact edge tight; recover the full emitter width across the first 2.5 mm.
        float transition = smoothstep(0.0, 2.5, localGap * footprint.w);
        float penumbra = mix(0.2 * localGap, gap, transition);
        vec2 radius = 0.5 * max(0.4 * texel, footprint.xy * penumbra);
        float visible = 0.0, weightSum = 0.0;
        for (int i = 0; i < 32; ++i) {
            vec2 p = emitterSample(i);
            float w = 1.0 - smoothstep(0.86, 1.0, max(abs(p.x), abs(p.y)));
            float gap = blockerGap(depths, receiver.xy + p * radius, receiver, slope, mapSize);
            visible += w * step(gap, 0.0);
            weightSum += w;
        }
        return mix(1.0, visible / weightSum, intensity);
    }
    #endif
`;

const occlusionSampling = `
    varying vec3 pcbPosition;
    uniform float pcbOcclusionStrength;
    uniform sampler2D pcbDepthTop, pcbDepthBottom, pcbDepthTiles;
    uniform vec4 pcbFootprint;
    uniform vec2 pcbLevels;
    uniform float pcbBias, pcbPixelsPerMm;
    // Intersect the ray segment within a cell against its two captured heights.
    float overlapDepth(vec2 heights, float entryZ, float exitZ) {
        if (min(heights.x, heights.y) <= 0.0) return -1.0;
        float upper = mix(pcbLevels.x, pcbLevels.y, heights.x);
        float lower = mix(pcbLevels.y, pcbLevels.x, heights.y);
        return min(upper - min(entryZ, exitZ), max(entryZ, exitZ) - lower) - pcbBias;
    }
    // RG encloses every column. BA is the slab common to all columns (empty if
    // any texel is empty). The response denominator only grows along the ray.
    bool skipHeightTile(ivec2 tile, float z, float exitZ, float softness, inout float best) {
        vec4 bounds = texelFetch(pcbDepthTiles, tile, 0);
        best = max(best, overlapDepth(bounds.ba, z, z) / softness);
        return overlapDepth(bounds.rg, z, exitZ) <= best * softness;
    }
    float gridExit(vec2 edge, vec2 start, vec2 invSpeed, bvec2 stationary, float limit) {
        vec2 t = mix(abs(edge - start) * invSpeed, vec2(1e30), stationary);
        return min(limit, min(t.x, t.y));
    }
    float reflectionOcclusion(vec3 ray, vec3 worldN, float roughness) {
        ivec2 size = textureSize(pcbDepthTop, 0);
        vec3 origin = pcbPosition + worldN * pcbBias;
        vec2 scale = pcbFootprint.zw * vec2(size);
        vec2 start = (origin.xy - pcbFootprint.xy) * scale + 0.5 * vec2(size);
        vec2 speed = ray.xy * scale; // texels per mm along the unit ray
        vec2 invSpeed = 1.0 / max(abs(speed), vec2(1e-12));
        vec2 forward = step(vec2(0.0), speed);
        vec2 edge = mix(vec2(0.0), vec2(size), forward);
        bvec2 stationary = lessThan(abs(speed), vec2(1e-12));
        float zEdge = ray.z >= 0.0 ? pcbLevels.y : pcbLevels.x;
        float limit = gridExit(edge, start, invSpeed, stationary, abs(zEdge - origin.z) / max(abs(ray.z), 1e-12));
        float distanceMm = 0.0, best = 0.0;
        float projectedLength = max(abs(speed.x), abs(speed.y)) * limit;
        float coarseEnd = projectedLength > ${heightTileSize * 2}.0 ? 0.0 : limit;
        float fineEnd = projectedLength > 1.0 ? 0.0 : limit;
        int coarseRow = (size.y + ${heightTileSize - 1}) / ${heightTileSize};
        // Remember exit distances when descending: siblings share their parent's lookup.
        while (distanceMm < limit) {
            vec2 p = start + speed * distanceMm;
            ivec2 cell = ivec2(floor(p + sign(speed) * 0.0005));
            if (any(lessThan(cell, ivec2(0))) || any(greaterThanEqual(cell, size))) break;
            float z = origin.z + ray.z * distanceMm;
            float softness = 0.18 + distanceMm * roughness * 0.6;
            if (distanceMm >= coarseEnd) {
                ivec2 tile = cell / ${coarseTileSize};
                coarseEnd = gridExit((vec2(tile) + forward) * ${coarseTileSize}.0, start, invSpeed, stationary, limit);
                if (coarseEnd <= distanceMm) break;
                bool skip = skipHeightTile(tile + ivec2(0, coarseRow), z, origin.z + ray.z * coarseEnd, softness, best);
                if (best >= 1.0) return 1.0;
                if (skip) { distanceMm = coarseEnd; continue; }
            }
            if (distanceMm >= fineEnd) {
                ivec2 tile = cell / ${heightTileSize};
                fineEnd = gridExit((vec2(tile) + forward) * ${heightTileSize}.0, start, invSpeed, stationary, coarseEnd);
                if (fineEnd <= distanceMm) break;
                bool skip = skipHeightTile(tile, z, origin.z + ray.z * fineEnd, softness, best);
                if (best >= 1.0) return 1.0;
                if (skip) { distanceMm = fineEnd; continue; }
            }
            float end = gridExit(vec2(cell) + forward, start, invSpeed, stationary, fineEnd);
            vec2 height = vec2(texelFetch(pcbDepthTop, cell, 0).r,
                texelFetch(pcbDepthBottom, ivec2(size.x - 1 - cell.x, cell.y), 0).r);
            best = max(best, overlapDepth(height, z, origin.z + ray.z * end) / softness);
            if (best >= 1.0) return 1.0;
            if (end <= distanceMm) break;
            distanceMm = end;
        }
        return smoothstep(0.0, 1.0, best);
    }
    float blockerHeight(vec2 offset, float side, float coneWidth) {
        vec2 uv = (pcbPosition.xy + offset - pcbFootprint.xy) * pcbFootprint.zw + 0.5;
        if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0)))) return -10000.0;
        float lod = max(0.0, log2(coneWidth * pcbPixelsPerMm));
        float height = side > 0.0 ? textureLod(pcbDepthTop, uv, lod).r : textureLod(pcbDepthBottom, vec2(1.0 - uv.x, uv.y), lod).r;
        if (height == 0.0) return -10000.0;
        float origin = side > 0.0 ? pcbLevels.x : -pcbLevels.y;
        return origin + height * (pcbLevels.y - pcbLevels.x) - side * pcbPosition.z - pcbBias;
    }
    float horizon(vec2 direction, float distanceMm, float topWeight) {
        vec2 offset = direction * distanceMm;
        float coneWidth = distanceMm * 0.65;
        vec2 rise = vec2(0.0);
        if (topWeight > 0.0) rise.x = max(blockerHeight(offset, 1.0, coneWidth), 0.0);
        if (topWeight < 1.0) rise.y = max(blockerHeight(offset, -1.0, coneWidth), 0.0);
        vec2 squared = rise * rise;
        vec2 horizons = squared / (distanceMm * distanceMm + squared);
        return mix(horizons.y, horizons.x, topWeight);
    }
`;

const indirectOcclusion = `
    if (pcbOcclusionStrength > 0.0) {
        vec3 worldN = inverseTransformDirection(normal, viewMatrix);
        // Cosine-weighted fraction of the surface hemisphere above the board's XY plane.
        // A vertical wall receives diffuse light from both hemispheres along its entire height.
        float topWeight = clamp(0.5 * (1.0 + worldN.z), 0.0, 1.0);
        float blocked = 0.0;
        for (int i = 0; i < 8; i++) {
            float a = (float(i) + 0.5) * 0.78539816;
            vec2 dir = vec2(cos(a), sin(a));
            float nearHorizon = horizon(dir, 0.40, topWeight);
            float farHorizon = horizon(dir, 1.65, topWeight);
            float facing = clamp(1.0 + dot(worldN.xy, dir) * 2.0, 0.0, 2.0);
            blocked += facing * max(nearHorizon, 0.62 * farHorizon);
        }
        float visibility = clamp(1.0 - 0.85 * blocked / 8.0, 0.18, 1.0);
        reflectedLight.indirectDiffuse *= mix(1.0, visibility, pcbOcclusionStrength);

        vec3 ray = reflect(-inverseTransformDirection(geometryViewDir, viewMatrix), worldN);
        float reflectionBlock = reflectionOcclusion(ray, worldN, material.roughness);
        float specularVisibility = mix(1.0 - 0.82 * reflectionBlock, visibility, material.roughness);
        reflectedLight.indirectSpecular *= mix(1.0, specularVisibility, pcbOcclusionStrength);
    }
`;
