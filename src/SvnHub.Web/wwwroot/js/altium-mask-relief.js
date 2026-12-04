// The cubic B-spline used to smooth copper coverage extends two radii from
// the copper edge on each side. Lengths are in board millimetres.
export function maskFlowRadius(copperMm) {
    return Math.max(0.012, copperMm * 1.1);
}

export const maskShoulderWidthMm = 0.12;

// At the copper edge (t = 1/2), limit the vertical drop to half the film
// thickness, or half the copper step if it is smaller than the film.
export function maskEdgeWeight(copperMm, maskMm) {
    const drop = 0.5 * Math.min(1, maskMm / copperMm);
    return drop / (1 - drop);
}

const smoothDrop = t => t * t * t * (10 + t * (6 * t - 15));
const smoothDropSlope = t => 30 * (t * (1 - t)) ** 2;

// Ease a third of the remaining height out between the copper edge and the
// midpoint of the outer shoulder. The final band then has a gentler tangent.
const outerReliefReduction = 1 / 3;
const outerBlend = t => Math.max(0, Math.min(1, 4 * (t - 0.5)));

// Weight the two ends of a quintic transition. At t = 1/2 the drop is
// weight/(1+weight); both flats retain zero slope and curvature.
export function maskDrop(t, weight) {
    const upper = weight * smoothDrop(t);
    const lower = smoothDrop(1 - t);
    return (upper + lower * outerReliefReduction * smoothDrop(outerBlend(t))) / (upper + lower);
}

export function maskDropSlope(t, weight) {
    const lower = smoothDrop(1 - t);
    const denominator = weight * smoothDrop(t) + lower;
    const baseSlope = weight * smoothDropSlope(t) / (denominator * denominator);
    const blend = outerBlend(t);
    return baseSlope * (1 - outerReliefReduction * smoothDrop(blend)) +
        (lower / denominator) * 4 * outerReliefReduction * smoothDropSlope(blend);
}

// Slopes of two height fields in board millimetres. These are representative
// finish parameters, since the artwork does not specify a fabric or grain size.
export const maskRelief = `
    float grainHeight(vec2 cell) {
        vec3 p = fract(vec3(cell.xyx) * vec3(0.1031, 0.1030, 0.0973));
        p += dot(p, p.yzx + 33.33);
        return fract((p.x + p.y) * p.z);
    }
    vec2 grainGradient(vec2 p) {
        vec2 cell = floor(p), f = fract(p), t = f*f*(3.0 - 2.0*f);
        float a = grainHeight(cell), b = grainHeight(cell + vec2(1,0));
        float c = grainHeight(cell + vec2(0,1)), d = grainHeight(cell + 1.0);
        return 6.0*f*(1.0-f) * vec2(mix(b-a, d-c, t.y), mix(c-a, d-b, t.x));
    }
    vec2 maskSlope(vec2 mm) {
        // Crossing yarns, with alternating over/under at adjacent crossings.
        // Filter each direction separately so a grazing view can still resolve
        // ridges running along the foreshortened axis.
        // Period from the rectified MicroH7 photo. Heights are appearance
        // estimates in mm; differentiating height keeps depth independent of pitch.
        const vec2 pitch = vec2(0.76, 0.57);
        const vec2 heightAmplitude = vec2(0.00028, 0.00040);
        const float crossingAmplitude = 0.000304;
        const float tau = 6.2831853;
        vec2 cycles = mm / pitch;
        vec2 phase = tau * cycles;
        vec2 visible = 1.0 - smoothstep(vec2(0.20), vec2(0.50), fwidth(cycles));
        vec2 slope = (tau * heightAmplitude / pitch) * sin(phase) * visible;
        float crossing = 0.5 * (cycles.x + cycles.y);
        float other = 0.5 * (cycles.x - cycles.y);
        vec2 interlace = sin(tau * vec2(crossing, other)) *
            (1.0 - smoothstep(vec2(0.20), vec2(0.50), fwidth(vec2(crossing, other))));
        slope += (0.5 * tau * crossingAmplitude / pitch) *
            vec2(interlace.x + interlace.y, interlace.x - interlace.y);

        // Gradient of smoothly interpolated random micro-height, rotated so
        // its sampling grid does not line up with the weave.
        const mat2 rotation = mat2(0.8, 0.6, -0.6, 0.8);
        vec2 grain = rotation * mm / 0.045;
        vec2 dx = dFdx(grain), dy = dFdy(grain);
        float footprint = max(length(dx), length(dy));
        float resolved = 1.0 - smoothstep(1.0, 2.0, footprint);
        if (resolved > 0.0) {
            // Average the slope across the projected pixel while the grain is
            // partially resolved. The same filter works on a texel during baking.
            vec2 gradient;
            if (footprint < 0.15) {
                gradient = grainGradient(grain);
            } else {
                vec2 a = 0.25 * (dx + dy), b = 0.25 * (dx - dy);
                gradient = 0.25 * (grainGradient(grain-a) + grainGradient(grain+a) +
                                   grainGradient(grain-b) + grainGradient(grain+b));
            }
            slope += 0.024 * resolved * (transpose(rotation) * gradient);
        }
        return slope;
    }`;

export function applyMaskRelief(material, shoulderProfile) {
    const previous = material.onBeforeCompile, key = material.customProgramCacheKey();
    material.customProgramCacheKey = () => key + '/mask-relief';
    material.onBeforeCompile = function(shader, renderer) {
        previous.call(this, shader, renderer);
        shader.uniforms.shoulderProfile = { value: shoulderProfile };
        shader.vertexShader = maskVertexDeclarations + shader.vertexShader
            .replace('#include <begin_vertex>', '#include <begin_vertex>\n' + maskVertexAssignments);
        shader.fragmentShader = shader.fragmentShader
            .replace('#include <common>', '#include <common>\n' + meshMaskNormal)
            .replace('#include <normal_fragment_maps>', '#include <normal_fragment_maps>\nnormal = lacquerNormal(normal);');
    };
}

export const maskVertexDeclarations = 'attribute vec3 shoulder; varying vec3 maskShoulder; varying vec2 maskMm;\n';
export const maskVertexAssignments = 'maskShoulder = shoulder; maskMm = position.xy;';

export const meshMaskNormal = maskRelief + `
    varying vec2 maskMm;
    varying vec3 maskShoulder;
    uniform vec2 shoulderProfile; // signed copper height / width, edge weight
    float smoothDrop(float t) { return t*t*t * (10.0 + t * (6.0*t - 15.0)); }
    float smoothDropSlope(float t) { float u = t * (1.0 - t); return 30.0 * u * u; }
    vec3 lacquerNormal(vec3 n) {
        if (maskShoulder.z >= 0.0) {
            float t = maskShoulder.z;
            float weight = shoulderProfile.y;
            float lower = smoothDrop(1.0 - t);
            float denominator = weight * smoothDrop(t) + lower;
            float baseSlope = weight * smoothDropSlope(t) / (denominator * denominator);
            float blend = clamp(4.0 * (t - 0.5), 0.0, 1.0);
            const float reduction = ${outerReliefReduction};
            float slope = baseSlope * (1.0 - reduction * smoothDrop(blend))
                + (lower / denominator) * 4.0 * reduction * smoothDropSlope(blend);
            vec2 gradient = abs(shoulderProfile.x) * slope * maskShoulder.xy;
            vec3 up = sign(shoulderProfile.x) * viewMatrix[2].xyz;
            vec3 profile = up + viewMatrix[0].xyz * gradient.x + viewMatrix[1].xyz * gradient.y;
            n = normalize(profile) * (dot(n, up) < 0.0 ? -1.0 : 1.0);
        }
        vec2 slope = maskSlope(maskMm);
        vec3 g = viewMatrix[0].xyz * slope.x + viewMatrix[1].xyz * slope.y;
        return normalize(n - abs(dot(n, viewMatrix[2].xyz)) * (g - n * dot(n, g)));
    }`;
