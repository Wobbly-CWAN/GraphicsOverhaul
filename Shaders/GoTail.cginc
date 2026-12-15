// Graphics Overhaul: the tail above white (lighting step 1g, option B step 4).
// The screen encode is 1b's curve, (1 - exp(-x))^(1/2.2) per channel, which never reaches 1, so nothing in the frame
// gets past the bloom's threshold. Above a knee k (in x, above the brightest lit diffuse surface) the tail takes over:
// a log with the curve's value and slope at k, so emission, the sun and highlights keep values over 1 for bloom while
// everything under the knee stays exactly on 1b's curve.
//   _GOTail: x the knee k, y the curve at k, z its slope there, w the tail's strength a (0: no tail).
// Bloom.cs sets it per camera: on only where the mod's bloom runs (the linear path), off after each camera.
#ifndef GO_TAIL_INCLUDED
#define GO_TAIL_INCLUDED

float4 _GOTail;

// What the tail adds on top of 1b's curve, per channel: 0 at and under the knee, and with the tail off.
float3 GoTailAdd(float3 x)
{
    if (_GOTail.w <= 0) return 0;
    float3 over = max(0, x - _GOTail.x);
    float3 tail = _GOTail.y + _GOTail.w * log(1 + _GOTail.z * over / _GOTail.w);
    float3 curve = pow(1 - exp(-max(x, _GOTail.x)), 1.0 / 2.2);
    return x > _GOTail.x ? tail - curve : 0;
}

#endif
