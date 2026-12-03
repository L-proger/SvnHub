import * as THREE from '../lib/three/three.module.min.js';
import { geometry, selectionColors } from './altium-probe-geometry.js';
import { sweepShader } from './altium-board-selection.js';

// The SVG's paint fallbacks are the document colours. For coverage, measure
// each material at full opacity, retaining the channels of overlapping layers.
const coverageStyle = `<style>
    svg { --substrate: black; --drill: black; --background: black;
          --copper: red; --mask: lime; --silk: blue; }
    [opacity] { opacity: 1; }
    #soldermask, #silkscreen { mix-blend-mode: screen; }
</style>`;

function vectorImage(source) {
    const root = /<svg\b[^>]*>/.exec(source);
    const size = /viewBox="0 0 ([\d.]+) ([\d.]+)"/.exec(root[0]);
    return { width: Number(size[1]), height: Number(size[2]), body: source.slice(root.index + root[0].length) };
}

async function rasterize(vector, rect, resolution, colorSpace, anisotropy, style = '') {
    const width = rect.z * vector.width;
    const height = rect.w * vector.height;
    const scale = resolution / Math.max(width, height);
    // UV has its origin at the bottom left; SVG uses the top left.
    const box = [rect.x * vector.width, (1 - rect.y - rect.w) * vector.height, width, height].join(' ');
    const header = `<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" width="${Math.max(1, Math.round(width * scale))}" height="${Math.max(1, Math.round(height * scale))}" viewBox="${box}" preserveAspectRatio="none">`;
    const url = URL.createObjectURL(new Blob([header, style, vector.body], { type: 'image/svg+xml' }));
    try {
        const texture = await new THREE.TextureLoader().loadAsync(url);
        texture.colorSpace = colorSpace;
        texture.anisotropy = anisotropy;
        return texture;
    } finally {
        URL.revokeObjectURL(url);
    }
}

// Bake the surface normal and BRDF parameters together on the GPU. Sampling a
// small physical neighbourhood rounds the shoulder of the trace under the resist.
// This runs once per tile, independent of camera motion and screen resolution.
function bakeFinish(renderer, coverage, size, side) {
    const { width, height } = coverage.image;
    const target = new THREE.WebGLRenderTarget(width, height, {
        depthBuffer: false, generateMipmaps: true, minFilter: THREE.LinearMipmapLinearFilter,
        anisotropy: coverage.anisotropy
    });
    const material = new THREE.ShaderMaterial({
        uniforms: {
            coverage: { value: coverage }, sizeMm: { value: size },
            texelMm: { value: new THREE.Vector2(size.x / width, size.y / height) },
            thickness: { value: new THREE.Vector2(side.copperMm, side.maskMm) }
        },
        vertexShader: 'varying vec2 p; void main(){p=uv; gl_Position=vec4(position.xy, 0., 1.);}',
        fragmentShader: `
            varying vec2 p;
            uniform sampler2D coverage;
            uniform vec2 sizeMm, texelMm, thickness;
            float elevation(vec2 coord, float lod) {
                vec2 layer = textureLod(coverage, coord, lod).rg;
                // The liquid mask partially levels the step at a buried copper edge.
                return thickness.x * layer.r * mix(1.0, 0.65, layer.g) + thickness.y * layer.g;
            }
            void main() {
                vec3 layers = texture2D(coverage, p).rgb;
                float radius = max(0.012, thickness.x * 1.1);
                vec2 stepMm = max(texelMm, vec2(radius));
                vec2 stepUv = stepMm / sizeMm;
                float lod = max(0.0, log2(radius / max(texelMm.x, texelMm.y)));
                // Scharr gradient, sampled in millimetres on both axes.
                vec2 slope = vec2(0.0);
                for (int j = -1; j <= 1; j++) {
                    for (int i = -1; i <= 1; i++) {
                        vec2 offset = vec2(float(i), float(j));
                        vec2 weight = vec2(j == 0 ? 10.0 : 3.0, i == 0 ? 10.0 : 3.0);
                        slope += elevation(p + offset * stepUv, lod) * offset * weight;
                    }
                }
                vec3 n = normalize(vec3(-slope / (32.0 * stepMm), 1.0));
                float exposed = layers.r * (1.0 - layers.g) * (1.0 - layers.b);
                float rough = mix(mix(0.72, 0.43, layers.g), 0.29, exposed);
                gl_FragColor = vec4((n.xy * 127.0 + 128.0) / 255.0, mix(rough, 0.78, layers.b), 0.94 * exposed);
            }`
    });
    const quad = new THREE.Mesh(new THREE.PlaneGeometry(2, 2), material);
    quad.frustumCulled = false;
    const previous = renderer.getRenderTarget();
    try {
        renderer.setRenderTarget(target);
        renderer.render(quad, new THREE.Camera());
    } finally {
        renderer.setRenderTarget(previous);
        material.dispose();
        quad.geometry.dispose();
        coverage.dispose();
    }
    return target;
}

const surfaceShader = `
uniform sampler2D pcbFinish;
uniform sampler2D pcbSelection;
uniform bool hasSelection;
uniform vec3 primaryTint, relatedTint;
${sweepShader}
uniform sampler2D detailArtwork;
uniform sampler2D detailFinish;
uniform vec4 detailRect;
uniform float sideSign;

vec4 surfaceSample(sampler2D overview, sampler2D detail, vec2 uv, vec2 dx, vec2 dy) {
    vec4 base = textureGrad(overview, uv, dx, dy);
    if (detailRect.z <= 0.0) return base;
    vec2 p = (uv - detailRect.xy) / detailRect.zw;
    vec2 edge = min(p, 1.0 - p);
    float fade = smoothstep(0.0, 0.015, min(edge.x, edge.y));
    if (fade <= 0.0) return base;
    return mix(base, textureGrad(detail, p, dx / detailRect.zw, dy / detailRect.zw), fade);
}
`;

// Selection texture: red selects the primary tint, green marks the moving band,
// blue stores progress across the shape, and alpha is antialiased shape coverage.
function sweepGradient(ctx, primary, x1, y1, x2, y2, start = 0, end = 1) {
    const gradient = ctx.createLinearGradient(x1, y1, x2, y2);
    const colorAt = progress => `rgb(${primary ? 255 : 0},255,${Math.round(255 * progress)})`;
    gradient.addColorStop(0, colorAt(start));
    gradient.addColorStop(1, colorAt(end));
    return gradient;
}

function strokeTrack(ctx, points, primary) {
    const lengths = [];
    let total = 0;
    for (let i = 2; i < points.length; i += 2) {
        total += Math.hypot(points[i] - points[i-2], points[i+1] - points[i-1]);
        lengths.push(total);
    }
    if (!total) return false;
    let previous = 0;
    for (const [index, end] of lengths.entries()) {
        if (end === previous) continue;
        const i = index * 2;
        ctx.strokeStyle = sweepGradient(ctx, primary, points[i], points[i+1], points[i+2], points[i+3],
            previous / total, end / total);
        ctx.beginPath();
        ctx.moveTo(points[i], points[i+1]);
        ctx.lineTo(points[i+2], points[i+3]);
        ctx.stroke();
        previous = end;
    }
    return true;
}

export async function boardSurface(side, width, height, bottom, renderer, redraw, phase) {
    const artwork = vectorImage(side.artwork);
    const resolution = Math.min(2048, renderer.capabilities.maxTextureSize);
    const anisotropy = Math.min(8, renderer.capabilities.getMaxAnisotropy());
    const full = new THREE.Vector4(0, 0, 1, 1);
    async function maps(rect) {
        const [art, layers] = await Promise.all([
            rasterize(artwork, rect, resolution, THREE.SRGBColorSpace, anisotropy),
            rasterize(artwork, rect, resolution, THREE.NoColorSpace, anisotropy, coverageStyle)
        ]);
        return [art, bakeFinish(renderer, layers, new THREE.Vector2(width * rect.z, height * rect.w), side)];
    }
    const [map, finish] = await maps(full);
    const uniforms = {
        pcbSelection: { value: null }, hasSelection: { value: false },
        sweepPhase: phase, primaryTint: { value: new THREE.Color(selectionColors.primary) },
        relatedTint: { value: new THREE.Color(selectionColors.related) },
        pcbFinish: { value: finish.texture }, detailArtwork: { value: map }, detailFinish: { value: finish.texture },
        detailRect: { value: new THREE.Vector4(0, 0, 0, 0) },
        sideSign: { value: bottom ? -1 : 1 }
    };
    const material = new THREE.MeshStandardMaterial({ map });
    material.onBeforeCompile = shader => {
        Object.assign(shader.uniforms, uniforms);
        shader.fragmentShader = shader.fragmentShader
            .replace('#include <map_pars_fragment>', '#include <map_pars_fragment>\n' + surfaceShader)
            .replace('#include <map_fragment>', `
                vec2 uvDx = dFdx(vMapUv), uvDy = dFdy(vMapUv);
                diffuseColor.rgb *= surfaceSample(map, detailArtwork, vMapUv, uvDx, uvDy).rgb;
                vec4 finish = surfaceSample(pcbFinish, detailFinish, vMapUv, uvDx, uvDy);`)
            .replace('#include <roughnessmap_fragment>', 'float roughnessFactor = finish.b;')
            .replace('#include <metalnessmap_fragment>', 'float metalnessFactor = finish.a;')
            .replace('#include <normal_fragment_maps>', `
                vec2 xy = (finish.rg * 255.0 - 128.0) / 127.0;
                float nz = sqrt(max(0.0, 1.0 - dot(xy, xy)));
                normal = normalize(normal * nz + sideSign * xy.x * viewMatrix[0].xyz + xy.y * viewMatrix[1].xyz);`)
            .replace('#include <tonemapping_fragment>', `#include <tonemapping_fragment>
                if (hasSelection) {
                    vec4 marker = texture2D(pcbSelection, vMapUv);
                    vec3 tint = mix(relatedTint, primaryTint, marker.r);
                    vec3 glintTint = mix(vec3(0.65, 0.96, 1.0), vec3(1.0, 0.91, 0.62), marker.r);
                    tint = mix(tint, glintTint, marker.g * selectionGlint(marker.b));
                    gl_FragColor.rgb = mix(gl_FragColor.rgb, tint, marker.a);
                }`);
    };

    function setSelection(entries) {
        uniforms.hasSelection.value = entries.length > 0;
        if (!entries.length) return false;
        let hasSweep = false;
        const scale = resolution / Math.max(width, height);
        let texture = uniforms.pcbSelection.value;
        if (!texture) {
            const canvas = document.createElement('canvas');
            canvas.width = Math.max(1, Math.round(width * scale));
            canvas.height = Math.max(1, Math.round(height * scale));
            texture = new THREE.CanvasTexture(canvas);
            texture.colorSpace = THREE.NoColorSpace;
            texture.anisotropy = anisotropy;
            uniforms.pcbSelection.value = texture;
        }
        const canvas = texture.image;
        const ctx = canvas.getContext('2d');
        ctx.resetTransform();
        ctx.clearRect(0, 0, canvas.width, canvas.height);
        ctx.setTransform((bottom ? -1 : 1) * canvas.width / width, 0, 0, canvas.height / height,
            canvas.width / 2, canvas.height / 2);
        ctx.lineCap = ctx.lineJoin = 'round';
        for (const { shape, color } of entries) {
            const primary = color === selectionColors.primary;
            const isTrack = shape.kind === 'track' || shape.kind === 'arc';
            ctx.fillStyle = ctx.strokeStyle = primary ? '#f00' : '#000';
            ctx.lineWidth = isTrack ? Math.max(shape.width, 2 / scale) : 2 / scale;
            if (isTrack && strokeTrack(ctx, shape.points, primary)) {
                hasSweep = true;
                continue;
            }
            const path = new Path2D(geometry(shape));
            if (shape.kind === 'pad' && shape.width > 0 && shape.height > 0) {
                const [x, y] = shape.points;
                const angle = (shape.angle + (shape.height > shape.width ? 90 : 0)) * Math.PI / 180;
                const halfLength = Math.max(shape.width, shape.height) / 2;
                const dx = halfLength * Math.cos(angle), dy = halfLength * Math.sin(angle);
                ctx.fillStyle = ctx.strokeStyle = sweepGradient(ctx, primary, x - dx, y - dy, x + dx, y + dy);
                hasSweep = true;
            }
            ctx.stroke(path);
            if (shape.kind === 'pad' || shape.kind === 'via') ctx.fill(path);
        }
        texture.needsUpdate = true;
        return hasSweep;
    }

    // Keep one close-up for the visible face and one rasterization in flight per side.
    // The overview remains valid everywhere during a pan or while a new tile loads.
    let wanted = null;
    let busy = false;
    let detailTarget;
    let disposed = false;
    function releaseDetail() {
        if (!detailTarget) return;
        uniforms.detailArtwork.value.dispose();
        detailTarget.dispose();
        detailTarget = null;
        uniforms.detailArtwork.value = map;
        uniforms.detailFinish.value = finish.texture;
        uniforms.detailRect.value.set(0, 0, 0, 0);
    }
    async function detail(rect) {
        wanted = rect;
        if (!rect) {
            releaseDetail();
            return;
        }
        if (disposed || busy || rect.equals(uniforms.detailRect.value)) return;
        busy = true;
        try {
            const [art, target] = await maps(rect);
            if (!wanted?.equals(rect)) {
                art.dispose();
                target.dispose();
                return;
            }
            releaseDetail();
            uniforms.detailArtwork.value = art;
            detailTarget = target;
            uniforms.detailFinish.value = target.texture;
            uniforms.detailRect.value.copy(rect);
            redraw();
        } catch (error) {
            console.warn('PCB detail texture could not be loaded.', error);
        } finally {
            busy = false;
            if (wanted && !wanted.equals(rect)) void detail(wanted);
        }
    }
    return { material, detail, setSelection, dispose() {
        disposed = true;
        wanted = null;
        releaseDetail();
        uniforms.pcbSelection.value?.dispose();
        map.dispose();
        finish.dispose();
        material.dispose();
    } };
}

// Clip the board face against the six camera planes. This also works when the
// viewport centre misses the board or only a sliver is visible at a grazing angle.
export function detailRect(camera, width, height, z, bottom) {
    const matrix = new THREE.Matrix4().multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse);
    const frustum = new THREE.Frustum().setFromProjectionMatrix(matrix);
    let polygon = [[-1,-1], [1,-1], [1,1], [-1,1]].map(([x,y]) => new THREE.Vector3(x * width/2, y * height/2, z));
    for (const plane of frustum.planes) {
        const clipped = [];
        for (let i = 0; i < polygon.length; i++) {
            const a = polygon[i], b = polygon[(i + 1) % polygon.length];
            const da = plane.distanceToPoint(a), db = plane.distanceToPoint(b);
            if (da >= 0) clipped.push(a);
            if ((da >= 0) !== (db >= 0)) clipped.push(a.clone().lerp(b, da / (da - db)));
        }
        polygon = clipped;
    }
    if (!polygon.length) return null;
    const box = new THREE.Box3().setFromPoints(polygon);
    const visible = Math.max(box.max.x - box.min.x, box.max.y - box.min.y);
    const board = Math.max(width, height);
    const level = Math.floor(Math.log2(board / (1.5 * visible)));
    if (level < 1 || !Number.isFinite(level)) return null;
    const span = board / 2 ** level;
    const w = Math.min(span / width, 1), h = Math.min(span / height, 1);
    const center = box.getCenter(new THREE.Vector3());
    function origin(c, size) {
        const grid = size / 8;
        return THREE.MathUtils.clamp(Math.round((c - size / 2) / grid) * grid, 0, 1 - size);
    }
    return new THREE.Vector4(origin(0.5 + (bottom ? -1 : 1) * center.x / width, w),
        origin(0.5 + center.y / height, h), w, h);
}
