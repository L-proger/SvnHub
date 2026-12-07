import * as THREE from '../lib/three/three.module.min.js';
import { geometry, selectionColors } from './altium-probe-geometry.js';
import { sweepShader } from './altium-board-selection.js';
import { maskFlowRadius, maskRelief } from './altium-mask-relief.js';

export const exposedCopper = { roughness: 0.29, metalness: 0.94 };
export const solderMaskRoughness = 0.18;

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
    const body = new Blob([source.slice(root.index + root[0].length)]);
    return { width: Number(size[1]), height: Number(size[2]), body };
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

// Convolve copper coverage in board space. Each sample contributes according to
// its distance from the evaluation point, including the fractional cell position.
// Return the cubic B-spline weight and its derivative along the filtered axis.
const copperKernel = `
    vec2 kernel(float offset, float scale) {
        float t = abs(offset) / scale;
        float a = max(2.0 - t, 0.0), b = max(1.0 - t, 0.0);
        return vec2(a*a*a - 4.0*b*b*b, sign(offset) * (3.0 / scale) * (a*a - 4.0*b*b));
    }`;

// Bake the surface normal and BRDF parameters together on the GPU. Sampling a
// small physical neighbourhood rounds the shoulder of the trace under the resist.
// This runs once per tile, independent of camera motion and screen resolution.
function createFinishBaker(renderer, side, sideSign) {
    const radius = maskFlowRadius(side.copperMm);
    const kernelScale = step => THREE.MathUtils.clamp(1.5 * radius / step, 1, 2);
    const vertexShader = 'varying vec2 p; void main(){p=uv; gl_Position=vec4(position.xy, 0., 1.);}';
    // Keep native X precision for the horizontal derivative. Only the filter's
    // sampling rows are needed for the second pass. Pack both results in RGBA8.
    const horizontalMaterial = new THREE.ShaderMaterial({
        uniforms: {
            coverage: { value: null }, columns: { value: 0 }, scale: { value: 0 }, lod: { value: 0 }
        },
        vertexShader,
        fragmentShader: `
            varying vec2 p;
            uniform sampler2D coverage;
            uniform float columns, scale, lod;
            ${copperKernel}
            vec2 pack16(float v) {
                float n = floor(clamp(v, 0.0, 1.0) * 65535.0 + 0.5);
                return vec2(floor(n / 256.0), mod(n, 256.0)) / 255.0;
            }
            void main() {
                float pos = p.x * columns - 0.5, start = floor(pos) - 3.0;
                vec2 sums = vec2(0.0), weights = vec2(0.0);
                for (int i = 0; i < 8; ++i) {
                    float col = start + float(i);
                    vec2 k = kernel(col - pos, scale);
                    sums += k * textureLod(coverage, vec2((col + 0.5) / columns, p.y), lod).r;
                    weights += k;
                }
                float height = sums.x / weights.x;
                float slope = (sums.y - height * weights.y) / weights.x;
                gl_FragColor = vec4(pack16(height), pack16(0.5 + 0.5 * slope));
            }`
    });
    const material = new THREE.ShaderMaterial({
        uniforms: {
            coverage: { value: null }, sizeMm: { value: new THREE.Vector2() },
            tileOriginMm: { value: new THREE.Vector2() }, sideSign: { value: sideSign },
            horizontalCopper: { value: null }, rows: { value: 0 }, scale: { value: 0 },
            stepMm: { value: new THREE.Vector2() }, texelMm: { value: new THREE.Vector2() },
            thickness: { value: new THREE.Vector2(side.copperMm, side.maskMm) }
        },
        vertexShader,
        fragmentShader: `
            varying vec2 p;
            uniform sampler2D coverage, horizontalCopper;
            uniform float rows, scale;
            uniform vec2 stepMm;
            uniform vec2 sizeMm, texelMm, thickness;
            uniform vec2 tileOriginMm;
            uniform float sideSign;
            ${maskRelief}
            ${copperKernel}
            vec2 coveredCopperSlope() {
                float pos = p.y * rows - 0.5, start = floor(pos) - 3.0;
                vec2 sums = vec2(0.0), weights = vec2(0.0);
                float dx = 0.0;
                const vec2 unpack16 = vec2(256.0, 1.0) / 257.0;
                for (int i = 0; i < 8; ++i) {
                    float row = start + float(i);
                    vec2 k = kernel(row - pos, scale);
                    vec4 data = textureLod(horizontalCopper, vec2(p.x, (row + 0.5) / rows), 0.0);
                    sums += k * dot(data.rg, unpack16);
                    dx += k.x * (2.0 * dot(data.ba, unpack16) - 1.0);
                    weights += k;
                }
                float dy = sums.y - (sums.x / weights.x) * weights.y;
                return (0.65 * thickness.x) * vec2(dx, dy) / (weights.x * stepMm);
            }
            void main() {
                vec3 layers = textureLod(coverage, p, 0.0).rgb;
                // The developed opening cuts the coating at its artwork boundary. Resolve
                // that height step at the native texel scale, separately from mask flow.
                vec2 texelUv = texelMm / sizeMm;
                vec2 x = vec2(0.5 * texelUv.x, 0.0), y = vec2(0.0, 0.5 * texelUv.y);
                vec2 dx = textureLod(coverage, p + x, 0.0).rg - textureLod(coverage, p - x, 0.0).rg;
                vec2 dy = textureLod(coverage, p + y, 0.0).rg - textureLod(coverage, p - y, 0.0).rg;
                vec2 copperSlope = thickness.x * vec2(dx.r, dy.r) / texelMm;
                if (layers.g > 0.0) copperSlope = mix(copperSlope, coveredCopperSlope(), layers.g);
                vec2 maskEdgeSlope = thickness.y * vec2(dx.g, dy.g) / texelMm;
                vec2 boardAxes = vec2(sideSign, 1.0);
                vec2 boardMm = (tileOriginMm + p * sizeMm) * boardAxes;
                float maskCoverage = ${side.maskOpacity === 0 ? '0.0' : 'layers.g'};
                // Bake the visible interface once, including antialiased mask openings.
                float weaveStrength = mix(copperWeaveStrength * layers.r, 1.0, maskCoverage);
                vec2 relief = weaveSlope(boardMm) * weaveStrength + lacquerGrainSlope(boardMm) * maskCoverage;
                vec3 n = normalize(vec3(-(copperSlope + maskEdgeSlope + relief * boardAxes * (1.0 - layers.b)), 1.0));
                float exposed = layers.r * (1.0 - layers.g) * (1.0 - layers.b);
                float rough = mix(mix(0.72, ${solderMaskRoughness}, layers.g), ${exposedCopper.roughness}, exposed);
                // Unbiased rounding of the RG8 normal avoids coherent bands in specular highlights.
                float noise = fract(52.9829189 * fract(dot(gl_FragCoord.xy, vec2(0.06711056, 0.00583715))));
                vec2 encoded = floor(n.xy * 127.0 + 128.0 + noise) / 255.0;
                gl_FragColor = vec4(encoded, mix(rough, 0.78, layers.b), ${exposedCopper.metalness} * exposed);
            }`
    });
    const quad = new THREE.Mesh(new THREE.PlaneGeometry(2, 2), horizontalMaterial);
    quad.frustumCulled = false;
    const camera = new THREE.Camera();

    function bake(coverage, size, origin) {
        const { width, height } = coverage.image;
        const columns = Math.min(width, Math.max(1, Math.round(size.x / (0.75 * radius))));
        const rows = Math.min(height, Math.max(1, Math.round(size.y / (0.75 * radius))));
        const horizontal = new THREE.WebGLRenderTarget(width, rows, {
            depthBuffer: false, minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter
        });
        const target = new THREE.WebGLRenderTarget(width, height, {
            depthBuffer: false, generateMipmaps: true, minFilter: THREE.LinearMipmapLinearFilter,
            anisotropy: coverage.anisotropy
        });
        const x = horizontalMaterial.uniforms, y = material.uniforms;
        x.coverage.value = y.coverage.value = coverage;
        x.columns.value = columns;
        x.scale.value = kernelScale(size.x / columns);
        x.lod.value = Math.log2(Math.min(width / columns, height / rows));
        y.horizontalCopper.value = horizontal.texture;
        y.rows.value = rows;
        y.scale.value = kernelScale(size.y / rows);
        y.sizeMm.value.copy(size);
        y.tileOriginMm.value.copy(origin);
        y.stepMm.value.set(size.x / columns, size.y / rows);
        y.texelMm.value.set(size.x / width, size.y / height);

        const previous = renderer.getRenderTarget();
        try {
            quad.material = horizontalMaterial;
            renderer.setRenderTarget(horizontal);
            renderer.render(quad, camera);
            quad.material = material;
            renderer.setRenderTarget(target);
            renderer.render(quad, camera);
            return target;
        } catch (error) {
            target.dispose();
            throw error;
        } finally {
            renderer.setRenderTarget(previous);
            horizontal.dispose();
            x.coverage.value = y.coverage.value = y.horizontalCopper.value = null;
        }
    }
    return { bake, dispose() {
        horizontalMaterial.dispose();
        material.dispose();
        quad.geometry.dispose();
    } };
}

const tileBlendMargin = 0.06;
const selectionShader = `
uniform sampler2D pcbSelection;
uniform bool hasSelection;
uniform vec3 primaryTint, relatedTint;
${sweepShader}`;
const selectionTint = uv => `
    if (hasSelection) {
        vec4 marker = texture2D(pcbSelection, ${uv});
        vec3 tint = mix(relatedTint, primaryTint, marker.r);
        vec3 glintTint = mix(vec3(1.0, 0.96, 0.72), vec3(1.0, 0.91, 0.62), marker.r);
        tint = mix(tint, glintTint, marker.g * selectionGlint(marker.b));
        gl_FragColor.rgb = mix(gl_FragColor.rgb, tint, marker.a);
    }`;
const surfaceShader = `
uniform sampler2D pcbFinish;
${selectionShader}
uniform sampler2D detailArtwork;
uniform sampler2D detailFinish;
uniform vec4 detailRect;
uniform sampler2D nearArtwork;
uniform sampler2D nearFinish;
uniform vec4 nearRect;
uniform float sideSign;

float tileWeight(vec2 uv, vec4 rect) {
    if (rect.z <= 0.0) return 0.0;
    vec2 p = (uv - rect.xy) / rect.zw;
    // At a physical board edge there is no neighbouring overview to blend into.
    vec2 low = mix(vec2(1.0), p, greaterThan(rect.xy, vec2(0.0)));
    vec2 high = mix(vec2(1.0), 1.0 - p, lessThan(rect.xy + rect.zw, vec2(1.0)));
    vec2 edge = min(low, high);
    return smoothstep(0.0, ${tileBlendMargin}, min(edge.x, edge.y));
}
vec4 sampleTile(sampler2D tile, vec4 rect, vec2 uv, vec2 dx, vec2 dy) {
    return textureGrad(tile, (uv - rect.xy) / rect.zw, dx / rect.zw, dy / rect.zw);
}
vec4 surfaceSample(sampler2D overview, sampler2D detail, sampler2D nearMap,
                   vec2 uv, vec2 dx, vec2 dy, float viewWeight, float nearWeight) {
    if (nearWeight >= 1.0) return sampleTile(nearMap, nearRect, uv, dx, dy);
    vec4 colour;
    if (viewWeight >= 1.0) colour = sampleTile(detail, detailRect, uv, dx, dy);
    else {
        colour = textureGrad(overview, uv, dx, dy);
        if (viewWeight > 0.0) colour = mix(colour, sampleTile(detail, detailRect, uv, dx, dy), viewWeight);
    }
    if (nearWeight > 0.0) colour = mix(colour, sampleTile(nearMap, nearRect, uv, dx, dy), nearWeight);
    return colour;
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
    const baker = createFinishBaker(renderer, side, bottom ? -1 : 1);
    let layerStyle = '';
    async function maps(rect, isCurrent) {
        const style = layerStyle;
        const images = await Promise.allSettled([
            rasterize(artwork, rect, resolution, THREE.SRGBColorSpace, anisotropy, layerStyle),
            rasterize(artwork, rect, resolution, THREE.NoColorSpace, anisotropy, coverageStyle + layerStyle)
        ]);
        const failure = images.find(image => image.status === 'rejected');
        if (failure || style !== layerStyle || (isCurrent && !isCurrent())) {
            for (const image of images) image.value?.dispose();
            if (failure) throw failure.reason;
            return null;
        }
        const [art, layers] = images.map(image => image.value);
        try {
            const size = new THREE.Vector2(width * rect.z, height * rect.w);
            const origin = new THREE.Vector2(width * (rect.x - 0.5), height * (rect.y - 0.5));
            return [art, baker.bake(layers, size, origin)];
        } catch (error) {
            art.dispose();
            throw error;
        } finally {
            layers.dispose();
        }
    }
    let map, finish;
    try {
        [map, finish] = await maps(full);
    } catch (error) {
        baker.dispose();
        throw error;
    }
    const uniforms = {
        pcbSelection: { value: null }, hasSelection: { value: false },
        sweepPhase: phase, primaryTint: { value: new THREE.Color(selectionColors.primary) },
        relatedTint: { value: new THREE.Color(selectionColors.boardNet) },
        pcbFinish: { value: finish.texture }, detailArtwork: { value: map }, detailFinish: { value: finish.texture },
        detailRect: { value: new THREE.Vector4(0, 0, 0, 0) },
        nearArtwork: { value: map }, nearFinish: { value: finish.texture },
        nearRect: { value: new THREE.Vector4(0, 0, 0, 0) },
        sideSign: { value: bottom ? -1 : 1 }
    };
    const material = new THREE.MeshStandardMaterial({ map });
    material.onBeforeCompile = shader => {
        Object.assign(shader.uniforms, uniforms);
        shader.fragmentShader = shader.fragmentShader
            .replace('#include <map_pars_fragment>', '#include <map_pars_fragment>\n' + surfaceShader)
            .replace('#include <map_fragment>', `
                vec2 uvDx = dFdx(vMapUv), uvDy = dFdy(vMapUv);
                float viewWeight = tileWeight(vMapUv, detailRect), nearWeight = tileWeight(vMapUv, nearRect);
                diffuseColor.rgb *= surfaceSample(map, detailArtwork, nearArtwork, vMapUv, uvDx, uvDy, viewWeight, nearWeight).rgb;
                vec4 finish = surfaceSample(pcbFinish, detailFinish, nearFinish, vMapUv, uvDx, uvDy, viewWeight, nearWeight);`)
            .replace('#include <roughnessmap_fragment>', 'float roughnessFactor = finish.b;')
            .replace('#include <metalnessmap_fragment>', 'float metalnessFactor = finish.a;')
            .replace('#include <normal_fragment_maps>', `
                vec2 xy = (finish.rg * 255.0 - 128.0) / 127.0;
                float nz = sqrt(max(0.0, 1.0 - dot(xy, xy)));
                normal = normalize(normal * nz + sideSign * xy.x * viewMatrix[0].xyz + xy.y * viewMatrix[1].xyz);`)
            .replace('#include <tonemapping_fragment>', `#include <tonemapping_fragment>
                ${selectionTint('vMapUv')}`);
    };

    function applySelection(target) {
        target.customProgramCacheKey = () => 'pcb-mesh-selection';
        target.onBeforeCompile = shader => {
            Object.assign(shader.uniforms, uniforms, { boardUvScale: { value:
                new THREE.Vector2((bottom ? -1 : 1)/width, 1/height) } });
            shader.vertexShader = 'varying vec2 boardUv; uniform vec2 boardUvScale;\n' + shader.vertexShader
                .replace('#include <begin_vertex>', '#include <begin_vertex>\nboardUv = 0.5 + position.xy * boardUvScale;');
            shader.fragmentShader = shader.fragmentShader
                .replace('#include <common>', '#include <common>\nvarying vec2 boardUv;\n' + selectionShader)
                .replace('#include <tonemapping_fragment>', '#include <tonemapping_fragment>\n' + selectionTint('boardUv'));
        };
    }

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

    // Cover the view first. Only grazing views may also need a finer foreground tile.
    // Serialize rasterizations and discard superseded results when the camera moves.
    const tiles = [
        { rect: uniforms.detailRect, artwork: uniforms.detailArtwork, finish: uniforms.detailFinish },
        { rect: uniforms.nearRect, artwork: uniforms.nearArtwork, finish: uniforms.nearFinish }
    ];
    let wanted = [];
    let busy = false;
    function release(tile) {
        if (!tile.target) return;
        tile.artwork.value.dispose();
        tile.target.dispose();
        tile.target = null;
        tile.artwork.value = map;
        tile.finish.value = finish.texture;
        tile.rect.value.set(0, 0, 0, 0);
    }
    function retireUnused() {
        let removed = false;
        for (const [i, tile] of tiles.entries()) {
            if (!wanted[i] && tile.target) {
                release(tile);
                removed = true;
            }
        }
        if (removed) redraw();
    }
    async function detail(rects = []) {
        wanted = rects;
        if (!rects.some(Boolean)) {
            retireUnused();
            return;
        }
        if (busy) return;
        busy = true;
        try {
            let request;
            do {
                request = wanted;
                for (let i = tiles.length - 1; i >= 0; i--) {
                    const tile = tiles[i];
                    const rect = request[i];
                    if (!rect || rect.equals(tile.rect.value)) continue;
                    try {
                        const isCurrent = () => wanted[i]?.equals(rect);
                        const result = await maps(rect, isCurrent);
                        if (!result) break;
                        const [art, target] = result;
                        if (isCurrent()) {
                            release(tile);
                            tile.artwork.value = art;
                            tile.finish.value = target.texture;
                            tile.target = target;
                            tile.rect.value.copy(rect);
                            redraw();
                        } else {
                            art.dispose();
                            target.dispose();
                        }
                    } catch (error) {
                        console.warn('PCB detail texture could not be loaded.', error);
                    }
                    if (request !== wanted) break;
                }
            } while (request !== wanted);
            if (wanted.every((rect, i) => !rect || rect.equals(tiles[i].rect.value))) retireUnused();
        } finally {
            busy = false;
        }
    }
    function pauseDetail() {
        // Cancel pending tiles while retaining the installed ones for the same view on return.
        if (busy) wanted = tiles.map(tile => tile.target ? tile.rect.value.clone() : null);
    }
    function detailForCamera(camera, z, focus) {
        const canvas = renderer.domElement;
        return detail(detailRects(camera, width, height, z, bottom, canvas.width, canvas.height, resolution, wanted, focus));
    }
    function textures() {
        return [map, finish.texture, uniforms.pcbSelection.value,
            ...tiles.flatMap(tile => [tile.artwork.value, tile.finish.value])];
    }
    let layerVersion = 0;
    async function setLayerStyle(css) {
        const style = css ? '<style>' + css + '</style>' : '';
        if (layerStyle === style) return;
        layerStyle = style;
        const version = ++layerVersion;
        await detail();
        const result = await maps(full, () => version === layerVersion);
        if (!result) return;
        if (version !== layerVersion) { result[0].dispose(); result[1].dispose(); return; }
        map.dispose(); finish.dispose();
        [map, finish] = result;
        material.map = map;
        uniforms.pcbFinish.value = finish.texture;
        for (const tile of tiles) {
            release(tile);
            tile.artwork.value = map;
            tile.finish.value = finish.texture;
        }
        wanted = [];
        redraw();
        return true;
    }
    return { material, textures, clearDetail: () => detail(), pauseDetail, detailForCamera, setSelection, setLayerStyle, applySelection, dispose() {
        layerVersion++;
        wanted = [];
        baker.dispose();
        tiles.forEach(release);
        uniforms.pcbSelection.value?.dispose();
        map.dispose();
        finish.dispose();
        material.dispose();
    } };
}

// Clip the board face against the six camera planes. This also works when the
// viewport centre misses the board or only a sliver is visible at a grazing angle.
function visibleFace(matrix, width, height, z) {
    const frustum = new THREE.Frustum().setFromProjectionMatrix(matrix);
    let polygon = [[-1,-1], [1,-1], [1,1], [-1,1]].map(([x,y]) => new THREE.Vector3(x * width/2, y * height/2, z));
    for (const plane of frustum.planes) polygon = clipPolygon(polygon, p => plane.distanceToPoint(p));
    return polygon;
}

function clipPolygon(polygon, distance) {
    const clipped = [];
    for (let i = 0; i < polygon.length; i++) {
        const a = polygon[i], b = polygon[(i + 1) % polygon.length];
        const da = distance(a), db = distance(b);
        if (da >= 0) clipped.push(a);
        if ((da >= 0) !== (db >= 0)) clipped.push(a.clone().lerp(b, da / (da - db)));
    }
    return clipped;
}

// Largest singular value of the screen projection's Jacobian (framebuffer pixels per board mm).
function pixelsPerMm(matrix, x, y, invW, pixelWidth, pixelHeight) {
    const m = matrix.elements;
    const sx = pixelWidth * 0.5 * invW, sy = pixelHeight * 0.5 * invW;
    const xx = sx * (m[0] - x * m[3]), xy = sx * (m[4] - x * m[7]);
    const yx = sy * (m[1] - y * m[3]), yy = sy * (m[5] - y * m[7]);
    return 0.5 * (Math.hypot(xx + yy, yx - xy) + Math.hypot(xx - yy, yx + xy));
}

// Leave room to pan inside a tile. Judge reuse against its fixed bounds, so
// small successive movements accumulate and in-flight rasterizations can finish.
function footprintRect(points, width, height, bottom, previous) {
    const us = points.map(p => THREE.MathUtils.clamp(0.5 + (bottom ? -p.x : p.x) / width, 0, 1));
    const vs = points.map(p => THREE.MathUtils.clamp(0.5 + p.y / height, 0, 1));
    const left = Math.min(...us), right = Math.max(...us);
    const low = Math.min(...vs), high = Math.max(...vs);
    function sizeFor(extent) {
        return Math.min(1, 2 ** (Math.ceil(4 * Math.log2(extent / 0.75)) / 4));
    }
    const w = sizeFor(right - left), h = sizeFor(high - low);
    function fits(min, max, origin, size, desiredSize) {
        const end = origin + size;
        const margin = size * tileBlendMargin;
        return size <= desiredSize * 1.25
            && (origin === 0 || min >= origin + margin)
            && (end >= 1 || max <= end - margin);
    }
    if (previous && fits(left, right, previous.x, previous.z, w)
        && fits(low, high, previous.y, previous.w, h)) return previous;

    const x = THREE.MathUtils.clamp((left + right - w) / 2, 0, 1 - w);
    const y = THREE.MathUtils.clamp((low + high - h) / 2, 0, 1 - h);
    return new THREE.Vector4(x, y, w, h);
}

export function detailRects(camera, width, height, z, bottom, pixelWidth, pixelHeight, resolution, previous = [], focus = null) {
    const matrix = new THREE.Matrix4().multiplyMatrices(camera.projectionMatrix, camera.matrixWorldInverse);
    const face = visibleFace(matrix, width, height, z);
    if (face.length < 3) return [];
    const projected = face.map(p => new THREE.Vector4(p.x, p.y, z, 1).applyMatrix4(matrix));
    const demand = Math.max(...projected.map(p =>
        pixelsPerMm(matrix, p.x / p.w, p.y / p.w, 1 / p.w, pixelWidth, pixelHeight)));
    const overviewDensity = resolution / Math.max(width, height);
    // Separate entry and exit thresholds keep levels from toggling at a boundary.
    if (demand * (previous.some(Boolean) ? 1.5 : 1.25) <= overviewDensity) return [];

    const view = footprintRect(face, width, height, bottom, previous[0]);
    if (view.z <= 0 || view.w <= 0) return [];
    const density = rect => resolution / Math.max(rect.z * width, rect.w * height);
    const viewDensity = density(view);
    const tiles = [viewDensity > overviewDensity * (previous[0] ? 1 : 1.125) ? view : null];
    // The overview of the visible face can span the entire board at grazing angles.
    // Budget the fine tile from magnification at the inspected screen position.
    if (demand <= viewDensity * 0.8) return tiles;
    const screen = focus ? focus.clone().project(camera) : new THREE.Vector3();
    if (Math.abs(screen.x) > 1 || Math.abs(screen.y) > 1 || Math.abs(screen.z) > 1) screen.set(0, 0, 0);
    const ray = new THREE.Raycaster();
    ray.setFromCamera(screen, camera);
    const point = new THREE.Vector3();
    if (!ray.ray.intersectPlane(new THREE.Plane(new THREE.Vector3(0, 0, 1), -z), point)
        || Math.abs(point.x) > width / 2 || Math.abs(point.y) > height / 2
        || Math.abs(point.clone().project(camera).z) > 1) {
        // Over background, use the visible polygon's projected barycentre.
        // Perspective-correct interpolation gives foreground vertices more weight.
        point.set(0, 0, 0);
        let total = 0;
        face.forEach((vertex, i) => {
            const weight = 1 / projected[i].w;
            point.addScaledVector(vertex, weight);
            total += weight;
        });
        point.divideScalar(total);
    }
    const clip = new THREE.Vector4(point.x, point.y, z, 1).applyMatrix4(matrix);
    const localDensity = pixelsPerMm(matrix, clip.x / clip.w, clip.y / clip.w, 1 / clip.w, pixelWidth, pixelHeight);
    if (localDensity <= viewDensity * (previous[1] ? 0.8 : 1)) return tiles;
    const boardSpan = Math.max(width, height);
    const level = Math.ceil(4 * Math.log2(1.25 * localDensity / overviewDensity));
    const span = boardSpan / 2 ** (level / 4);
    const w = Math.min(span / width, view.z), h = Math.min(span / height, view.w);
    if (w === view.z && h === view.w) return tiles;
    const u = 0.5 + (bottom ? -point.x : point.x) / width, v = 0.5 + point.y / height;
    const near = new THREE.Vector4(THREE.MathUtils.clamp(u - w / 2, view.x, view.x + view.z - w),
        THREE.MathUtils.clamp(v - h / 2, view.y, view.y + view.w - h), w, h);
    const last = previous[1];
    // Keep the inspected neighbourhood (central half of the new tile) sharp during slight moves.
    if (last && density(last) >= 0.95 * localDensity && density(last) <= 2 * localDensity
        && near.x + w * 0.25 >= last.x && near.x + w * 0.75 <= last.x + last.z
        && near.y + h * 0.25 >= last.y && near.y + h * 0.75 <= last.y + last.w
        && u >= last.x && u <= last.x + last.z && v >= last.y && v <= last.y + last.w) {
        tiles.push(last);
    } else {
        tiles.push(near);
    }
    return tiles;
}
