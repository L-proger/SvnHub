import * as THREE from '../lib/three/three.module.min.js';

// Half extents on a plane one unit from the origin, in the emitter's local axes.
const softboxes = [
    { axis: [-0.85, 0.45, 1], halfSize: [0.16, 0.09], radiance: [6.0, 5.65, 5.2], intensity: 1.55 },
    { axis: [1, 0.2, 0.35], halfSize: [0.14, 0.66], radiance: [2.1, 2.55, 3.1], intensity: 0.15 },
    { axis: [0.85, -0.55, -1], halfSize: [0.14, 0.08], radiance: [3.7, 3.8, 4.0], intensity: 1.45 }
];

// Capture a linear HDR studio with two softboxes and a strip light. The same
// PMREM provides the blurred backdrop and the roughness-dependent reflections.
export function studioEnvironment(renderer) {
    const studio = new THREE.Scene();
    const shell = new THREE.Mesh(new THREE.BoxGeometry(10, 10, 10), new THREE.ShaderMaterial({
        side: THREE.BackSide,
        vertexShader: 'varying vec3 direction; void main(){ direction = position; gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0); }',
        fragmentShader: `
            varying vec3 direction;
            float softbox(vec3 d, vec3 axis, vec2 halfSize) {
                axis = normalize(axis);
                float facing = dot(d, axis);
                if (facing <= 0.0) return 0.0;
                vec3 right = normalize(cross(axis, vec3(0.0, 0.0, 1.0)));
                vec2 uv = vec2(dot(d, right), dot(d, cross(right, axis))) / facing;
                vec2 edge = abs(uv) / halfSize;
                return 1.0 - smoothstep(0.86, 1.0, max(edge.x, edge.y));
            }
            void main() {
                vec3 d = normalize(direction);
                float sweep = smoothstep(-0.32, 0.68, dot(d.xy, vec2(-0.46, 0.89)));
                vec3 room = mix(vec3(0.055, 0.072, 0.095), vec3(0.39, 0.43, 0.47), sweep);
                ${softboxes.map(({ radiance, axis, halfSize }) =>
                    `room += vec3(${radiance}) * softbox(d, vec3(${axis}), vec2(${halfSize}));`).join('\n')}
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

export function fitStudioShadows(lights, bounds) {
    const center = bounds.getCenter(new THREE.Vector3());
    const dimensions = bounds.getSize(new THREE.Vector3());
    const span = Math.max(0.01, dimensions.length());
    return lights.map((light, i) => {
        const axis = new THREE.Vector3(...softboxes[i].axis).normalize();
        light.position.copy(center).addScaledVector(axis, span);
        light.target.position.copy(center);
        light.castShadow = true;
        light.shadow.mapSize.set(2048, 2048);
        light.shadow.normalBias = span / 3500;
        light.shadow.bias = -0.00005;
        const camera = light.shadow.camera;
        camera.up.set(0, 0, 1); // Match the orientation of the rectangular emitter in the environment.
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

// The assembled PCB is static. Capture its outermost opaque surfaces from each
// side once. World-space lookups keep contacts stable while orbiting or zooming.
export function applyBoardOcclusion(renderer, assembly, bounds, thickness) {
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
    let top, bottom;
    try {
        assembly.traverse(object => {
            if (!object.isMesh) return;
            originals.set(object, object.material);
            object.material = Array.isArray(object.material) ? object.material.map(depthMaterial) : depthMaterial(object.material);
        });
        renderer.setClearColor(0x000000, 0);
        top = capture(false);
        bottom = capture(true);
    } catch (error) {
        top?.dispose();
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
        pcbFootprint: { value: new THREE.Vector4(center.x, center.y, 1 / width, 1 / height) },
        pcbLevels: { value: new THREE.Vector3(minZ, maxZ, thickness * 0.5) },
        pcbBias: { value: Math.max(0.045, 0.75 / pixelsPerMm, floatHeights ? 0 : (maxZ - minZ) / 255) },
        pcbPixelsPerMm: { value: pixelsPerMm }
    };
    for (const material of materials) {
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
    return { strength, dispose() { top.dispose(); bottom.dispose(); } };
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
    uniform sampler2D pcbDepthTop, pcbDepthBottom;
    uniform vec4 pcbFootprint;
    uniform vec3 pcbLevels;
    uniform float pcbBias, pcbPixelsPerMm;
    float blockerHeight(vec2 offset, float side, float coneWidth) {
        vec2 uv = (pcbPosition.xy + offset - pcbFootprint.xy) * pcbFootprint.zw + 0.5;
        if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0)))) return -10000.0;
        float lod = max(0.0, log2(coneWidth * pcbPixelsPerMm));
        float height = side > 0.0 ? textureLod(pcbDepthTop, uv, lod).r : textureLod(pcbDepthBottom, vec2(1.0 - uv.x, uv.y), lod).r;
        if (height == 0.0) return -10000.0;
        float origin = side > 0.0 ? pcbLevels.x : -pcbLevels.y;
        return origin + height * (pcbLevels.y - pcbLevels.x) - side * pcbPosition.z - pcbBias;
    }
    float horizon(vec2 direction, float distanceMm, float side) {
        float rise = max(blockerHeight(direction * distanceMm, side, distanceMm * 0.65), 0.0);
        return rise * rise / (distanceMm * distanceMm + rise * rise);
    }
`;

const indirectOcclusion = `
    float pcbSide = pcbPosition.z >= pcbLevels.z ? 1.0 : -1.0;
    vec3 worldN = inverseTransformDirection(normal, viewMatrix);
    float blocked = 0.0;
    for (int i = 0; i < 8; i++) {
        float a = (float(i) + 0.5) * 0.78539816;
        vec2 dir = vec2(cos(a), sin(a));
        float nearHorizon = horizon(dir, 0.40, pcbSide);
        float farHorizon = horizon(dir, 1.65, pcbSide);
        float facing = clamp(1.0 + dot(worldN.xy, dir) * 2.0, 0.0, 2.0);
        blocked += facing * max(nearHorizon, 0.62 * farHorizon);
    }
    float visibility = clamp(1.0 - 0.85 * blocked / 8.0, 0.18, 1.0);
    reflectedLight.indirectDiffuse *= mix(1.0, visibility, pcbOcclusionStrength);

    vec3 ray = reflect(normalize(pcbPosition - cameraPosition), worldN);
    float reflectionBlock = 0.0;
    for (int i = 0; i < 3; i++) {
        float dist = 0.45 * exp2(float(i) * 1.5);
        float coneWidth = max(0.12, dist * (0.18 + 0.75 * material.roughness));
        float gap = blockerHeight(ray.xy * dist + worldN.xy * pcbBias, pcbSide, coneWidth) - pcbSide * ray.z * dist;
        reflectionBlock = max(reflectionBlock, smoothstep(0.0, 0.18 + dist * material.roughness * 0.6, gap));
    }
    float specularVisibility = mix(1.0 - 0.82 * reflectionBlock, visibility, material.roughness);
    reflectedLight.indirectSpecular *= mix(1.0, specularVisibility, pcbOcclusionStrength);
`;
