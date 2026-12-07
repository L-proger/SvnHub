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
const grainRelief = `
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
    vec2 lacquerGrainSlope(vec2 mm) {
        // Rotate the random micro-height grid relative to the weave.
        const mat2 rotation = mat2(0.8, 0.6, -0.6, 0.8);
        vec2 grain = rotation * mm / 0.045;
        vec2 dx = dFdx(grain), dy = dFdy(grain);
        float footprint = max(length(dx), length(dy));
        float resolved = 1.0 - smoothstep(1.0, 2.0, footprint);
        if (resolved == 0.0) return vec2(0.0);
        // Average across the projected pixel while the grain is partially resolved.
        vec2 gradient;
        if (footprint < 0.15) {
            gradient = grainGradient(grain);
        } else {
            vec2 a = 0.25 * (dx + dy), b = 0.25 * (dx - dy);
            gradient = 0.25 * (grainGradient(grain-a) + grainGradient(grain+a) +
                               grainGradient(grain-b) + grainGradient(grain+b));
        }
        return 0.024 * resolved * (transpose(rotation) * gradient);
    }`;

const weaveRelief = `
    const float copperWeaveStrength = 0.5;
    vec2 weaveBand(vec2 frequency) {
        return 1.0 - smoothstep(vec2(0.20), vec2(0.50), frequency);
    }
    vec2 weaveSlope(vec2 mm) {
        // Pitch from the rectified MicroH7 photo. Bundle widths and heights
        // approximate the imprint left by a 1080-like plain weave in resin.
        const vec2 pitch = vec2(0.76, 0.57);
        const vec2 heightMm = vec2(0.00062, 0.00080);
        const float tau = 6.2831853;
        vec2 cycles = mm / pitch;
        // Slight lateral wander along each bundle, continuous across PCB materials.
        vec2 bendPhase = cycles.yx * vec2(tau / 7.0, tau / 9.0);
        vec2 yarn = cycles + 0.035 * sin(bendPhase);
        vec2 footprint = fwidth(yarn);
        vec2 phase = tau * yarn;
        vec2 c = cos(phase), s = sin(phase);
        // Fourier coefficients of bands 44% and 68% of the pitch wide, rounded
        // by a Gaussian of sigma 0.085 pitches. Filter each harmonic in screen space.
        vec2 a = vec2(0.5422, 0.4661) * weaveBand(footprint);
        vec2 b = vec2(0.0662, -0.1628) * weaveBand(2.0 * footprint);
        vec2 d = vec2(-0.0496, 0.0074) * weaveBand(3.0 * footprint);
        vec2 c2 = 2.0 * c * c - 1.0;
        vec2 band = vec2(0.44, 0.68) + a*c + b*c2 + d*c*(2.0*c2-1.0);
        vec2 bandSlope = -tau * s * (a + 4.0*b*c + 3.0*d*(2.0*c2+1.0));

        // At a crossing one bundle rises and the other dips. On the next
        // crossing their roles reverse. Differentiate the same height field.
        vec2 diagonals = 0.5 * vec2(yarn.x + yarn.y, yarn.x - yarn.y);
        vec2 filterWeight = weaveBand(fwidth(diagonals));
        float lift = 0.75 * dot(cos(tau * diagonals), filterWeight) * 0.5;
        vec2 wave = -0.75 * tau * 0.25 * sin(tau * diagonals) * filterWeight;
        vec2 liftSlope = vec2(wave.x + wave.y, wave.x - wave.y);
        vec2 slope = heightMm * bandSlope * vec2(1.0 + lift, 1.0 - lift)
                   + (heightMm.x * band.x - heightMm.y * band.y) * liftSlope;
        vec2 bendSlope = 0.035 * vec2(tau / 7.0, tau / 9.0) * cos(bendPhase);
        return (slope + (slope * bendSlope).yx) / pitch;
    }`;

export const maskRelief = weaveRelief + grainRelief;

const boardSlopeNormal = `
    varying vec2 reliefMm;
    vec3 withBoardSlope(vec3 n, vec2 slope) {
        vec3 g = viewMatrix[0].xyz * slope.x + viewMatrix[1].xyz * slope.y;
        return normalize(n - abs(dot(n, viewMatrix[2].xyz)) * (g - n * dot(n, g)));
    }`;

export function applySurfaceRelief(material, shoulderProfile) {
    const previous = material.onBeforeCompile, key = material.customProgramCacheKey();
    material.customProgramCacheKey = () => key + (shoulderProfile ? '/mask-relief' : '/copper-weave');
    material.onBeforeCompile = function(shader, renderer) {
        previous.call(this, shader, renderer);
        if (shoulderProfile) shader.uniforms.shoulderProfile = { value: shoulderProfile };
        const declarations = shoulderProfile ? maskVertexDeclarations : reliefVertexDeclaration;
        const assignments = shoulderProfile ? maskVertexAssignments : reliefVertexAssignment;
        shader.vertexShader = declarations + shader.vertexShader
            .replace('#include <begin_vertex>', '#include <begin_vertex>\n' + assignments);
        const functions = shoulderProfile ? meshMaskNormal : weaveRelief + boardSlopeNormal;
        const normal = shoulderProfile ? 'lacquerNormal(normal)' : 'withBoardSlope(normal, copperWeaveStrength * weaveSlope(reliefMm))';
        shader.fragmentShader = shader.fragmentShader
            .replace('#include <common>', '#include <common>\n' + functions)
            .replace('#include <normal_fragment_maps>', '#include <normal_fragment_maps>\nnormal = ' + normal + ';');
    };
}

const reliefVertexDeclaration = 'varying vec2 reliefMm;\n';
const reliefVertexAssignment = 'reliefMm = position.xy;';
export const maskVertexDeclarations = reliefVertexDeclaration + 'attribute vec3 shoulder; varying vec3 maskShoulder;\n';
export const maskVertexAssignments = reliefVertexAssignment + ' maskShoulder = shoulder;';

export const meshMaskNormal = maskRelief + boardSlopeNormal + `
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
        return withBoardSlope(n, weaveSlope(reliefMm) + lacquerGrainSlope(reliefMm));
    }`;
