"""Bounded, one-shot PNG transfer on the authenticated WorldLink connection."""
import base64
import binascii
import hashlib
import re
import struct
import time
from . import contract

MAX_IMAGE_BYTES = 2 * 1024 * 1024
CHUNK_BYTES = 3072
IMAGE_TIMEOUT_S = 5
PNG_SIGNATURE = b'\x89PNG\r\n\x1a\n'
BEGIN_KEYS = frozenset(('ctl','session','generation','frame','op','seq','pose_seq','sim_ms','width','height','length','sha256'))
CHUNK_KEYS = frozenset(('ctl','session','generation','frame','offset','data'))

def check_png(png, width, height):
    """Check PNG framing, dimensions, CRCs and exact final IEND; do not inflate data."""
    if png[:8] != PNG_SIGNATURE: raise ValueError('invalid PNG signature')
    offset=8; first=True; idat=False
    while offset+12 <= len(png):
        n, kind=struct.unpack_from('>I4s',png,offset)
        end=offset+12+n
        if end>len(png): raise ValueError('truncated PNG chunk')
        chunk=png[offset+8:end-4]
        if (binascii.crc32(png[offset+4:end-4]) & 0xffffffff) != struct.unpack_from('>I',png,end-4)[0]:
            raise ValueError('PNG CRC mismatch')
        if first:
            if kind!=b'IHDR' or n!=13 or struct.unpack_from('>II',chunk)!=(width,height):
                raise ValueError('PNG dimensions differ from observation')
            first=False
        elif kind==b'IHDR': raise ValueError('duplicate PNG IHDR')
        if kind==b'IDAT':idat=True
        if kind==b'IEND':
            if n!=0 or end!=len(png) or not idat:raise ValueError('invalid PNG ending')
            return
        offset=end
    raise ValueError('missing PNG IEND')

class ImageWire:
    def __init__(self):self.reset()
    def reset(self):self.meta=None;self.data=bytearray();self.deadline=0
    def begin(self,obj,seq):
        if self.meta is not None or set(obj)!=BEGIN_KEYS:raise ValueError('invalid or overlapping image begin')
        if not contract.is_valid_id(obj['frame']) or not contract.is_valid_id(obj['op']):raise ValueError('invalid image ids')
        for k in ('seq','pose_seq','sim_ms','width','height','length'):
            if type(obj[k]) is not int or not 0<=obj[k]<=contract.MAX_SAFE_INTEGER:raise ValueError('invalid image field '+k)
        if obj['seq']!=seq or not 33<=obj['length']<=MAX_IMAGE_BYTES:raise ValueError('invalid image size or sequence')
        if not all(contract.MIN_IMAGE_SIDE<=obj[k]<=contract.MAX_IMAGE_SIDE for k in ('width','height')):raise ValueError('invalid image dimensions')
        if not isinstance(obj['sha256'],str) or not re.fullmatch('[0-9a-f]{64}',obj['sha256']):raise ValueError('invalid image hash')
        self.meta=dict(obj);self.deadline=time.monotonic()+IMAGE_TIMEOUT_S
    def chunk(self,obj):
        m=self.meta
        if m is None or time.monotonic()>self.deadline or set(obj)!=CHUNK_KEYS:raise ValueError('no active image transfer')
        if any(obj[k]!=m[k] for k in ('session','generation','frame')):raise ValueError('image chunk binding mismatch')
        if type(obj['offset']) is not int or obj['offset']!=len(self.data):raise ValueError('image chunk offset mismatch')
        if not isinstance(obj['data'],str) or not 1<=len(obj['data'])<=4096:raise ValueError('oversize or empty image chunk')
        try: part=base64.b64decode(obj['data'],validate=True)
        except (ValueError,binascii.Error) as e:raise ValueError('invalid base64 image chunk') from e
        remaining=m['length']-len(self.data)
        if len(part)!=min(CHUNK_BYTES,remaining) or not part:raise ValueError('wrong image chunk size')
        self.data.extend(part)
    def consume(self,msg):
        m=self.meta
        try:
            if m is None or time.monotonic()>self.deadline:raise ValueError('observation has no fresh image')
            if any(getattr(msg,k)!=m[k] for k in ('session','generation','frame','op','seq','pose_seq','sim_ms')):raise ValueError('image/observation binding mismatch')
            if (msg.image.width,msg.image.height)!=(m['width'],m['height']):raise ValueError('image/observation size mismatch')
            if len(self.data)!=m['length'] or hashlib.sha256(self.data).hexdigest()!=m['sha256']:raise ValueError('incomplete or corrupt image transfer')
            png=bytes(self.data);check_png(png,m['width'],m['height']);return png,m['sha256']
        finally:self.reset()
