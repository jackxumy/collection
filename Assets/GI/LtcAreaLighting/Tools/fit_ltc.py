"""Build isotropic GGX LTC lookup tables for the Unity shader (NumPy and SciPy)."""
from pathlib import Path

import numpy as np
from scipy.optimize import least_squares
from scipy.interpolate import RegularGridInterpolator
from scipy.stats import qmc

# Balance cosine and GGX half-vector integration samples. Reuse them between fits
# to keep the table deterministic and avoid discontinuities between texels.
samples = qmc.Sobol(2, scramble=True, seed=2026).random_base2(10)
azimuth = 2.0 * np.pi * samples[:, 1]
xy = np.column_stack((np.cos(azimuth), np.sin(azimuth)))
cosine_samples = np.column_stack((xy * np.sqrt(samples[:, :1]), np.sqrt(1.0 - samples[:, 0])))


def fit(roughness, grazing, initial=None):
    alpha = max(0.001, roughness ** 2)
    alpha_squared = alpha ** 2
    nv = max(0.0001, 1.0 - grazing ** 2)
    view = np.array([np.sqrt(1.0 - nv ** 2), 0.0, nv])
    hz = np.sqrt((1.0 - samples[:, 0]) / (1.0 + (alpha_squared - 1.0) * samples[:, 0]))
    half_vectors = np.column_stack((xy * np.sqrt(1.0 - hz[:, None] ** 2), hz))
    reflected = 2.0 * (half_vectors @ view)[:, None] * half_vectors - view
    directions = np.concatenate((cosine_samples, reflected), axis=0)

    half_way = directions + view
    half_way /= np.maximum(np.linalg.norm(half_way, axis=1)[:, None], 1e-10)
    vh = np.maximum(half_way @ view, 1e-8)
    nh = np.maximum(half_way[:, 2], 0.0)
    nl = np.maximum(directions[:, 2], 0.0)
    distribution = alpha_squared / (np.pi * (1.0 + (alpha_squared - 1.0) * nh ** 2) ** 2)
    ggx_pdf = np.where(half_way[:, 2] >= 0, distribution * nh / (4.0 * vh), 0.0)
    pdf = np.maximum(0.5 * (nl / np.pi + ggx_pdf), 1e-10)
    smith = 2.0 * nv * nl / np.maximum(
        nl * np.sqrt(alpha_squared + (1.0 - alpha_squared) * nv ** 2)
        + nv * np.sqrt(alpha_squared + (1.0 - alpha_squared) * nl ** 2), 1e-10)
    target = distribution * smith / (4.0 * nv)
    energy = np.mean(target / pdf)
    fresnel = np.mean(target * (1.0 - vh) ** 5 / pdf)
    desired = np.sqrt(np.maximum(target / max(energy, 1e-8) / pdf, 0.0))
    x, y, z = directions.T

    # Inverse LTC transform [[a,0,b],[0,1,0],[c,0,d]].
    # Parameterizing the determinant explicitly prevents invalid fitted lobes.
    def matrix(q):
        d = np.exp(q[1])
        b, c = q[2:]
        return np.exp(q[0]) + b * c / d, b, c, d

    def residual(q):
        a, b, c, d = matrix(q)
        tx = a * x + b * z
        tz = c * x + d * z
        norm_squared = tx ** 2 + y ** 2 + tz ** 2
        density = np.exp(q[0] + q[1]) * np.maximum(tz, 0.0) / (
            np.pi * np.maximum(norm_squared ** 2, 1e-15))
        return np.sqrt(np.maximum(density / pdf, 0.0)) - desired

    if initial is None:
        sine = view[0]
        initial = [np.log(max(1.0 / nv, 0.1)), np.log(alpha * nv), sine / nv, -sine * alpha]
    lower = np.array([-8.0, -12.0, -128.0, -8.0])
    upper = np.array([8.0, 4.0, 128.0, 8.0])
    guess = np.clip(initial, lower + 1e-5, upper - 1e-5)
    solution = least_squares(residual, guess, bounds=(lower, upper), max_nfev=35)
    return solution.x, energy, fresnel


def main():
    axis = np.linspace(0.0, 1.0, 25)
    inverse = np.empty((len(axis), len(axis), 4))
    amplitude = np.zeros_like(inverse)
    for column, roughness in enumerate(axis):
        guess = None
        for row, grazing in enumerate(axis):
            guess, energy, fresnel = fit(roughness, grazing, guess)
            inverse[row, column] = guess
            amplitude[row, column, :2] = energy, fresnel

    # Interpolate the determinant-preserving parameterization before packing.
    fine = np.linspace(0.0, 1.0, 64)
    coords = np.stack(np.meshgrid(fine, fine, indexing="ij"), axis=-1)
    fitted = RegularGridInterpolator((axis, axis), inverse)(coords)
    coefficients = RegularGridInterpolator((axis, axis), amplitude)(coords)
    directory = Path(__file__).resolve().parents[1] / "Resources" / "LtcAreaLighting"
    directory.mkdir(parents=True, exist_ok=True)
    for name, values in (("Matrix", fitted), ("Amplitude", coefficients)):
        packed = values.astype("<f2")
        if not np.isfinite(packed).all():
            raise ValueError(f"Non-finite coefficients in {name}")
        (directory / (name + ".bytes")).write_bytes(packed.tobytes())


if __name__ == "__main__":
    main()
