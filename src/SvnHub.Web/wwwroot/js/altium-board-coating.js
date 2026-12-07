import * as THREE from '../lib/three/three.module.min.js';
import { meshMaskNormal, maskVertexDeclarations, maskVertexAssignments } from './altium-mask-relief.js';

// Approximate the cured resin as a dielectric with IOR 1.5. Refraction keeps
// the optical path finite at grazing incidence. RGB and opacity are the CAD
// appearance at nominal film thickness, not measured absorption coefficients.
const optics = `
    float resinPath(float cosine) {
        return inversesqrt(1.0 - (1.0 - cosine * cosine) / 2.25);
    }
    float resinEntry(float cosine) {
        return 0.96 * (1.0 - pow(1.0 - cosine, 5.0));
    }
`;

function extend(material, key, uniforms, patch) {
    const previous = material.onBeforeCompile, previousKey = material.customProgramCacheKey();
    material.customProgramCacheKey = () => previousKey + '/' + key;
    material.onBeforeCompile = function(shader, renderer) {
        previous.call(this, shader, renderer);
        Object.assign(shader.uniforms, uniforms);
        shader.fragmentShader = patch(shader.fragmentShader);
    };
}

// RGB and W are the chromatic and neutral one-way optical densities. The
// light traverses the film twice. Diluting a continuous pigment scales its
// density; blending its transmittance with white would introduce clear paths.
export function filmOpticalDensity({ r, g, b }, opacity) {
    const density = value => -0.5 * Math.log(Math.max(1e-6, value));
    return new THREE.Vector4(opacity * density(r), opacity * density(g), opacity * density(b), density(1 - opacity));
}

export function boardCoating(renderer) {
    const target = new THREE.WebGLRenderTarget(1, 1, {
        minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter,
        depthTexture: new THREE.DepthTexture(1, 1, THREE.UnsignedIntType)
    });
    const capture = new THREE.Scene();
    const media = [new THREE.Vector4(), new THREE.Vector4()];
    const uniforms = {
        filmNormals: { value: target.texture }, filmDepth: { value: target.depthTexture },
        filmOpticalDensity: { value: media }
    };
    function addFilm(mesh, side, shoulderProfile) {
        const material = mesh.material, opacity = material.opacity;
        media[side].copy(filmOpticalDensity(material.color, opacity));
        const record = new THREE.ShaderMaterial({
            side: THREE.DoubleSide,
            uniforms: { faceId: { value: (side + 1) / 255 }, shoulderProfile: { value: shoulderProfile } },
            vertexShader: `${maskVertexDeclarations} varying vec3 filmNormal;
                void main() {
                    filmNormal = normalMatrix * normal;
                    ${maskVertexAssignments}
                    gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0);
                }`,
            fragmentShader: `varying vec3 filmNormal; uniform float faceId;
                ${meshMaskNormal}
                void main() {
                    gl_FragColor = vec4(lacquerNormal(normalize(filmNormal)) * 0.5 + 0.5, faceId);
                }`
        });
        const proxy = new THREE.Mesh(mesh.geometry, record);
        // Both passes use exactly the same buffers and world transform.
        proxy.matrixAutoUpdate = false;
        proxy.matrix = mesh.matrixWorld;
        proxy.userData.pcbLayer = mesh.userData.pcbLayer;
        capture.add(proxy);

        material.forceSinglePass = true;
        material.blending = THREE.CustomBlending;
        material.blendSrc = THREE.OneFactor;
        material.blendDst = THREE.OneMinusSrcAlphaFactor;
        extend(material, 'film-interface', { filmDensity: { value: media[side] } }, source => source
            .replace('#include <common>', '#include <common>\nuniform vec4 filmDensity;\n' + optics)
            .replace('#include <opaque_fragment>', `
                float filmCos = saturate(dot(normal, geometryViewDir));
                float scalarExit = resinEntry(filmCos) * exp(-filmDensity.w * resinPath(filmCos));
                // Pigment scatters a fraction of the incident light. The air /
                // resin interface has a dielectric specular lobe of its own.
                outgoingLight = totalSpecular + diffuseColor.a * totalDiffuse;
                gl_FragColor = vec4(outgoingLight, 1.0 - scalarExit);`));
    }

    function applyToReceiver(material) {
        // Wrap Three's physical lighting function, rather than duplicating its
        // light loops, shadow reads, BRDF or unrolling pragmas.
        extend(material, 'under-film', uniforms, source => source
            .replace('#include <lights_physical_pars_fragment>', `#include <lights_physical_pars_fragment>
                uniform sampler2D filmNormals, filmDepth;
                uniform vec4 filmOpticalDensity[2];
                vec3 filmNormal;
                vec4 density;
                ${optics}
                vec3 throughFilm(vec3 direction) {
                    float c = saturate(dot(filmNormal, direction));
                    return resinEntry(c) * exp(-(density.rgb + density.w) * resinPath(c));
                }
                void coatedDirect(IncidentLight light, vec3 p, vec3 n, vec3 v, vec3 cc,
                                   PhysicalMaterial surface, inout ReflectedLight reflected) {
                    if (density.w > 0.0) light.color *= throughFilm(light.direction);
                    RE_Direct_Physical(light, p, n, v, cc, surface, reflected);
                }
                #undef RE_Direct
                #define RE_Direct coatedDirect`)
            .replace('#include <lights_physical_fragment>', `#include <lights_physical_fragment>
                ivec2 pixel = ivec2(gl_FragCoord.xy);
                vec4 film = texelFetch(filmNormals, pixel, 0);
                density = vec4(0.0);
                if (film.a > 0.0 && texelFetch(filmDepth, pixel, 0).r < gl_FragCoord.z) {
                    density = filmOpticalDensity[int(round(film.a * 255.0)) - 1];
                    filmNormal = normalize(film.rgb * 2.0 - 1.0);
                    if (dot(filmNormal, vViewPosition) < 0.0) filmNormal = -filmNormal;
                }`)
            .replace('#include <lights_fragment_end>', `#include <lights_fragment_end>
                if (density.w > 0.0) {
                    // The prefiltered studio environment has no individual lights.
                    // Use a cosine-weighted mean incidence for diffuse irradiance
                    // and the reflection direction for the specular environment.
                    reflectedLight.indirectDiffuse *= resinEntry(2.0 / 3.0) *
                        exp(-(density.rgb + density.w) * resinPath(2.0 / 3.0));
                    reflectedLight.indirectSpecular *= throughFilm(reflect(-geometryViewDir, normal));
                    vec3 pigmentExit = exp(-density.rgb * resinPath(saturate(dot(filmNormal, geometryViewDir))));
                    reflectedLight.directDiffuse *= pigmentExit;
                    reflectedLight.directSpecular *= pigmentExit;
                    reflectedLight.indirectDiffuse *= pigmentExit;
                    reflectedLight.indirectSpecular *= pigmentExit;
                }`));
    }

    // Blend surface radiance with transmitted radiance in linear HDR. Apply
    // the viewer's tone mapping / output transfer function once after blending.
    const gl = renderer.getContext();
    const supported = gl.getInternalformatParameter(gl.RENDERBUFFER, gl.RGBA16F, gl.SAMPLES);
    const canvasSamples = gl.getParameter(gl.SAMPLES);
    const samples = Array.from(supported).find(count => count <= canvasSamples) ?? 0;
    const linear = new THREE.WebGLRenderTarget(1, 1, {
        type: THREE.HalfFloatType, samples, resolveDepthBuffer: false
    });
    const output = new THREE.ShaderMaterial({
        uniforms: { frame: { value: linear.texture } }, depthTest: false, depthWrite: false,
        vertexShader: 'void main(){ gl_Position = vec4(position.xy, 0.0, 1.0); }',
        fragmentShader: `uniform sampler2D frame;
            void main() {
                gl_FragColor = texelFetch(frame, ivec2(gl_FragCoord.xy), 0);
                #include <tonemapping_fragment>
                #include <colorspace_fragment>
            }`
    });
    const triangle = new THREE.BufferGeometry();
    triangle.setAttribute('position', new THREE.Float32BufferAttribute([-1,-1,0, 3,-1,0, -1,3,0], 3));
    const screen = new THREE.Mesh(triangle, output);
    screen.frustumCulled = false;
    const size = new THREE.Vector2(), clear = new THREE.Color();
    const lastView = new THREE.Matrix4(), lastProjection = new THREE.Matrix4();
    function render(scene, camera) {
        renderer.getDrawingBufferSize(size);
        camera.updateMatrixWorld();
        const resized = size.x !== target.width || size.y !== target.height;
        if (resized) {
            target.setSize(size.x, size.y);
            linear.setSize(size.x, size.y);
        }
        const previous = renderer.getRenderTarget();
        try {
            // The board is static. Selection animation and light changes can
            // reuse the frontmost film sample until the camera or viewport moves.
            if (resized || !lastView.equals(camera.matrixWorldInverse) || !lastProjection.equals(camera.projectionMatrix)) {
                scene.updateMatrixWorld();
                const alpha = renderer.getClearAlpha();
                renderer.getClearColor(clear);
                const shadows = renderer.shadowMap.needsUpdate;
                try {
                    renderer.shadowMap.needsUpdate = false;
                    renderer.setRenderTarget(target);
                    renderer.setClearColor(0, 0);
                    renderer.render(capture, camera);
                } finally {
                    renderer.setClearColor(clear, alpha);
                    renderer.shadowMap.needsUpdate = shadows;
                }
                lastView.copy(camera.matrixWorldInverse);
                lastProjection.copy(camera.projectionMatrix);
            }
            renderer.setRenderTarget(linear);
            renderer.render(scene, camera);
        } finally {
            renderer.setRenderTarget(previous);
        }
        renderer.render(screen, camera);
    }
    function releaseBuffers() {
        target.setSize(1, 1);
        linear.setSize(1, 1);
        lastProjection.elements.fill(0);
    }
    function dispose() {
        target.dispose();
        linear.dispose();
        triangle.dispose();
        output.dispose();
        for (const proxy of capture.children) proxy.material.dispose();
    }
    function setLayers(hidden) {
        for (const proxy of capture.children) proxy.visible = !hidden.has(proxy.userData.pcbLayer);
        lastProjection.elements.fill(0);
    }
    return { addFilm, applyToReceiver, render, releaseBuffers, dispose, setLayers,
        textures: [target.texture, target.depthTexture, linear.texture] };
}
