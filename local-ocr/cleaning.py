"""Bounded, model-free planning for source-lettering reconstruction."""
from dataclasses import dataclass
from collections import OrderedDict
import base64
import hashlib
import math
import cv2
import numpy as np

MAX_SIDE = 512
CONTEXT = .6
NATIVE_CONTEXT = 96
MAX_REGION_TILES = 4
MAX_VIEW_TILES = 8
VERSION = 'lama-11d30fbb3000/cleaning-v7-opaque-gap-native512'
MAX_MASK_PIXELS = 262_144
MAX_CACHED_PIXELS = 1_048_576
MAX_NATIVE_PIXELS = 4_000_000
MAX_PNG_BYTES = 2_000_000
MAX_PNG_TEXT = 4*((MAX_PNG_BYTES+2)//3)
MAX_CACHED_PNG_TEXT = 8_388_608


class AllocationLimit(ValueError):
    """A region cannot be reconstructed within the existing patch/context budget."""


def bounded_geometry(image, box):
    height,width=image.shape[:2]
    box=intersect(box,width,height)
    context=context_box(box,width,height)
    if box[2]*box[3]>MAX_NATIVE_PIXELS or context[2]*context[3]>MAX_NATIVE_PIXELS:
        raise AllocationLimit('native-context-budget')
    return box,context


def png_header(png, shape):
    """Check decoded allocation from the PNG IHDR before calling the decoder."""
    if not isinstance(png,str) or len(png)<44 or len(png)>MAX_PNG_TEXT: return False
    try: header=base64.b64decode(png[:44],validate=True)
    except ValueError: return False
    if header[:16]!=b'\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR': return False
    width=int.from_bytes(header[16:20],'big');height=int.from_bytes(header[20:24],'big')
    return ((height,width)==shape and 0<width*height<=MAX_MASK_PIXELS
            and header[24:28]==bytes((8,0,0,0)) and header[28] in (0,1))


def intersect(box, width, height):
    x, y, w, h = map(int, box)
    left, top = max(0, x), max(0, y)
    right, bottom = min(width, x + w), min(height, y + h)
    return left, top, max(0, right-left), max(0, bottom-top)


def context_box(box, width, height):
    x, y, w, h = intersect(box, width, height)
    reach = max(32, int(max(w, h) * CONTEXT))
    return intersect((x-reach, y-reach, w+2*reach, h+2*reach), width, height)


def crop(image, box):
    x,y,w,h=box
    return image[y:y+h,x:x+w]


def digest_rows(digest, array, check=None):
    for index,row in enumerate(array):
        if check is not None and index % 32 == 0: check()
        digest.update(memoryview(np.ascontiguousarray(row)))


def context_digest(image, box, check=None):
    digest=hashlib.sha256()
    digest_rows(digest,crop(image,box),check)
    return digest.hexdigest()


def protection(box, protected):
    x,y,w,h=box
    output=np.zeros((h,w),np.uint8)
    for px,py,pw,ph in protected:
        left,top=max(x,px),max(y,py)
        right,bottom=min(x+w,px+pw),min(y+h,py+ph)
        if right>left and bottom>top: output[top-y:bottom-y,left-x:right-x]=1
    return output


def segmentation_mask(image, probability, protected, scale):
    """Keep detector-supported lettering and bounded, colour-similar halo pixels."""
    from ownership import hysteresis
    support=hysteresis(probability)
    if support is None or support.shape!=image.shape[:2]: return None
    support[protected!=0]=0
    strong=(probability>=.70)&(support!=0)
    weak=(probability<.70)&(support!=0)
    if strong.any() and weak.any():
        from_strong=cv2.distanceTransform(np.uint8(~strong),cv2.DIST_L2,cv2.DIST_MASK_PRECISE)
        halo=min(float(np.percentile(from_strong[weak],90)),8.0/scale)
        distance,nearest=cv2.distanceTransformWithLabels(1-support,cv2.DIST_L2,cv2.DIST_MASK_5,
                                                          labelType=cv2.DIST_LABEL_PIXEL)
        locations=np.flatnonzero(support)
        lab=cv2.cvtColor(image.astype(np.float32)/255,cv2.COLOR_BGR2LAB)
        nearest_lab=lab.reshape(-1,3)[locations[np.maximum(nearest-1,0)]]
        difference=np.linalg.norm(lab-nearest_lab,axis=2)
        support[(distance<=halo)&(difference<=8)&(protected==0)]=1
    # The high-confidence core supplies the stroke measurement; the rest is
    # still part of the hole but must not inflate that measurement.
    support[(support!=0)&~strong]=4
    support[protected!=0]=5
    return support


def ridge_widths(layer):
    """T19 measurement convention: twice the Euclidean distance-transform ridge.

    Raster quantization is intentional: a one- or two-pixel bar measures 2 px;
    a three- or four-pixel bar measures 4 px. Never subtract a pixel from the
    specified radius convention to make the thin-stroke branch trigger earlier.
    """
    if not layer.any(): return np.empty(0,np.float32)
    distance=cv2.distanceTransform(np.pad(layer.astype(np.uint8),1),cv2.DIST_L2,cv2.DIST_MASK_PRECISE)[1:-1,1:-1]
    ridge=(distance>0)&(distance>=cv2.dilate(distance,np.ones((3,3),np.uint8)))
    return 2*distance[ridge]


def stroke_p10(fill):
    values=ridge_widths(fill)
    return float(np.percentile(values,10)) if values.size else None


def outline_width(labels):
    # Each hard layer's thickness is 2x median ridge, as in T19 measurement.
    # Two nested outlines contribute their combined outward thickness.
    total=0.0
    for label in (2,3):
        widths=ridge_widths(labels==label)
        if widths.size: total+=float(np.median(widths))
    return total


@dataclass
class Plan:
    box: tuple
    context: tuple
    hole: np.ndarray
    alpha: np.ndarray
    kind: str
    tiles: tuple
    fallback: str | None
    tile_reason: str | None
    stroke: float | None
    working_stroke: float | None
    dilation: float
    mask_sha256: str

    def key(self,image,check=None):
        digest=hashlib.sha256(VERSION.encode('ascii'))
        x,y,_,_=self.context
        geometry=(self.context[2:],(self.box[0]-x,self.box[1]-y,*self.box[2:]),self.kind,
                  tuple((tx-x,ty-y,tw,th,ox-x,oy-y,ow,oh) for tx,ty,tw,th,ox,oy,ow,oh in self.tiles),
                  self.fallback,self.dilation,self.mask_sha256)
        digest.update(repr(geometry).encode('ascii'))
        digest_rows(digest,crop(image,self.context),check)
        return digest.hexdigest()

    def diagnostics(self,image,include_masks=False):
        result=dict(maskKind=self.kind,tileCount=len(self.tiles) if self.tiles else 1,
                    nativeTileCount=len(self.tiles),fallback=self.fallback,
                    contextBounds=list(self.context),contextSha256=context_digest(image,self.context),
                    patchSourceSha256=context_digest(image,self.box),version=VERSION,maskSha256=self.mask_sha256,
                    strokeP10=self.stroke,workingStrokeP10=self.working_stroke,dilation=self.dilation,
                    tileReason=self.tile_reason,
                    tiles=[list(tile[:4]) for tile in self.tiles])
        if include_masks:
            result['holeBounds']=list(self.box)
            result['holePng']=base64.b64encode(cv2.imencode('.png',self.hole)[1]).decode('ascii')
        return result


def native_tiles(hole,opaque,box,image_width,image_height):
    """Split at opaque glyph gaps while partitioning the complete feathered hole."""
    ys,xs=np.nonzero(hole)
    if not len(xs): return (), 'empty-hole'
    pieces=[(int(xs.min()),int(ys.min()),int(xs.max())+1,int(ys.max())+1)]
    useful=MAX_SIDE-2*NATIVE_CONTEXT
    while True:
        oversized=next((i for i,(x0,y0,x1,y1) in enumerate(pieces) if max(x1-x0,y1-y0)>useful),None)
        if oversized is None: break
        if len(pieces)>=MAX_REGION_TILES: return (), 'region-cap'
        x0,y0,x1,y1=pieces.pop(oversized)
        horizontal=x1-x0>=y1-y0
        segment=opaque[y0:y1,x0:x1]
        projection=np.any(segment,axis=0 if horizontal else 1)
        gaps=np.flatnonzero(~projection)
        occupied=np.flatnonzero(projection)
        if not len(occupied): return (), 'no-glyph-gap'
        gaps=gaps[(gaps>occupied[0])&(gaps<occupied[-1])]
        if not len(gaps): return (), 'no-glyph-gap'
        starts=np.r_[0,np.flatnonzero(np.diff(gaps)>1)+1]
        ends=np.r_[starts[1:]-1,len(gaps)-1]
        centers=(gaps[starts]+gaps[ends])//2
        split=int(centers[np.argmin(np.abs(centers-len(projection)/2))])
        raw=((x0,y0,x0+split,y1),(x0+split,y0,x1,y1)) if horizontal else ((x0,y0,x1,y0+split),(x0,y0+split,x1,y1))
        for ax,ay,bx,by in raw:
            py,px=np.nonzero(hole[ay:by,ax:bx])
            if len(px): pieces.append((ax+int(px.min()),ay+int(py.min()),ax+int(px.max())+1,ay+int(py.max())+1))
    tiles=[]
    for x0,y0,x1,y1 in sorted(pieces):
        x0+=box[0];x1+=box[0];y0+=box[1];y1+=box[1]
        if min(x0,y0,image_width-x1,image_height-y1)<NATIVE_CONTEXT:
            return (), 'edge-context'
        tw,th=min(MAX_SIDE,image_width),min(MAX_SIDE,image_height)
        left=min(max(0,(x0+x1-tw)//2),image_width-tw)
        top=min(max(0,(y0+y1-th)//2),image_height-th)
        tiles.append((left,top,tw,th,x0,y0,x1-x0,y1-y0))
    return tuple(tiles), None


def plan(image,box,labels=None,scale=1,protected=(),remaining_tiles=MAX_VIEW_TILES,measured_outline=None,check=None,mask_kind='glyph'):
    if check is not None: check()
    height,width=image.shape[:2]
    box,context=bounded_geometry(image,box)
    x,y,w,h=box
    if min(w,h)<2: return None
    protected_mask=protection(box,protected)
    kind='rect'; stroke=None; dilation=0.0
    if labels is not None and (labels.ndim!=2 or labels.dtype!=np.uint8 or labels.size>MAX_MASK_PIXELS
            or type(scale) is not int or scale<1 or labels.shape!=((h+scale-1)//scale,(w+scale-1)//scale)
            or np.any(labels>5)):
        labels=None
    if labels is None:
        hole=np.ones((h,w),np.uint8)*255
        alpha=np.ones((h,w),np.float32)
    else:
        # Index only the bounded output extent. Repeating by an untrusted stride
        # before slicing could otherwise allocate scale squared pixels.
        native=labels if scale==1 else labels[np.arange(h,dtype=np.int32)[:,None]//scale,
                                             np.arange(w,dtype=np.int32)[None,:]//scale]
        base=(native>=1)&(native<=4)
        if not base.any() and mask_kind!='seg': return plan(image,box,protected=protected,remaining_tiles=remaining_tiles,check=check)
        protected_mask|=(native==5).astype(np.uint8)
        base[protected_mask>0]=False
        stroke=stroke_p10((native==1)&(protected_mask==0))
        measured=outline_width(native) if measured_outline is None else float(measured_outline)
        if not math.isfinite(measured) or measured<0: measured=0
        dilation=max(2.0,.25*measured)
        distance=cv2.distanceTransform((~base).astype(np.uint8),cv2.DIST_L2,cv2.DIST_MASK_PRECISE) if base.any() else np.full(base.shape,np.inf,np.float32)
        # Euclidean disk dilation without a radius-squared kernel allocation.
        hole=np.uint8(distance<=dilation+2)*255
        alpha=np.clip((dilation+2-distance)/2,0,1).astype(np.float32)
        alpha[base]=1
        kind=mask_kind
    hole[protected_mask>0]=0
    alpha[(hole==0)|(protected_mask>0)]=0
    if check is not None: check()
    working=None if stroke is None else stroke*min(1,MAX_SIDE/max(context[2:]))
    tiles=();fallback=None;reason=None
    if kind in ('glyph','seg') and working is not None and working<2 and max(context[2:])>MAX_SIDE:
        tiles,reason=native_tiles(hole,alpha>=1,box,width,height)
        if not tiles:
            fallback='tile-budget' if reason=='region-cap' else 'tile-'+reason
        elif len(tiles)>remaining_tiles:
            tiles=();fallback='tile-budget';reason='view-cap'
    if tiles:
        left=min(context[0],min(tile[0] for tile in tiles))
        top=min(context[1],min(tile[1] for tile in tiles))
        right=max(context[0]+context[2],max(tile[0]+tile[2] for tile in tiles))
        bottom=max(context[1]+context[3],max(tile[1]+tile[3] for tile in tiles))
        context=(left,top,right-left,bottom-top)
        if context[2]*context[3]>MAX_NATIVE_PIXELS:
            raise AllocationLimit('native-context-budget')
    digest=hashlib.sha256()
    digest_rows(digest,hole,check)
    digest_rows(digest,alpha,check)
    return Plan(box,context,hole,alpha,kind,tiles,fallback,reason,stroke,working,dilation,digest.hexdigest())


def render(image,proposal,infer,check=None):
    """Every inference reads the original capture; blend only inside the final hole."""
    check=check or (lambda:None)
    if (proposal.box[2]*proposal.box[3]>MAX_NATIVE_PIXELS
            or proposal.context[2]*proposal.context[3]>MAX_NATIVE_PIXELS):
        raise AllocationLimit('native-context-budget')
    x,y,w,h=proposal.box
    rebuilt=crop(image,proposal.box).copy()
    tiles=proposal.tiles or ((*proposal.context,*proposal.box),)
    for tx,ty,tw,th,ox,oy,ow,oh in tiles:
        check()
        mask=np.zeros((th,tw),np.uint8)
        local=proposal.hole[oy-y:oy-y+oh,ox-x:ox-x+ow]
        left,top=max(tx,x),max(ty,y)
        right,bottom=min(tx+tw,x+w),min(ty+th,y+h)
        if right>left and bottom>top:
            mask[top-ty:bottom-ty,left-tx:right-tx]=proposal.hole[top-y:bottom-y,left-x:right-x]
        result=infer(image[ty:ty+th,tx:tx+tw],mask)
        check()
        if result.shape!=(th,tw,3) or result.dtype!=np.uint8: raise ValueError('Invalid inpainting result.')
        target=rebuilt[oy-y:oy-y+oh,ox-x:ox-x+ow]
        np.copyto(target,result[oy-ty:oy-ty+oh,ox-tx:ox-tx+ow],where=(local>0)[...,None])
    original=crop(image,proposal.box)
    # Bound composite temporaries independently of the complete patch plane.
    for top in range(0,h,128):
        check()
        alpha=proposal.alpha[top:top+128,...,None]
        blended=rebuilt[top:top+128].astype(np.float32)
        blended*=alpha
        blended+=original[top:top+128].astype(np.float32)*(1-alpha)
        np.rint(blended,out=blended);np.clip(blended,0,255,out=blended)
        rebuilt[top:top+128]=blended
    np.copyto(rebuilt,original,where=(proposal.hole==0)[...,None])
    check()
    return x,y,rebuilt


class MaskCache:
    """Encoded ownership is shared by reference; bounds count decoded pixels conservatively."""
    def __init__(self): self.entries=OrderedDict();self.pixels=0;self.encoded_chars=0
    def clear(self): self.entries.clear();self.pixels=0;self.encoded_chars=0
    def remember(self,image,region,ownership,protected=(),check=None,kind='glyph'):
        bounds=tuple(region['letteringBounds']); scale=ownership['scale']; png=ownership['png']
        if type(scale) is not int or scale<1 or not isinstance(png,str): return None
        shape=((bounds[3]+scale-1)//scale,(bounds[2]+scale-1)//scale)
        pixels=shape[0]*shape[1]
        if not png_header(png,shape): return None
        try: clipped,context=bounded_geometry(image,bounds)
        except AllocationLimit: return None
        if clipped!=bounds: return None
        identity=context_digest(image,context,check)
        core=tuple(region[key] for key in ('x','y','width','height'))
        relative=(tuple(core[i]-context[i] for i in (0,1))+core[2:],
                  (bounds[0]-context[0],bounds[1]-context[1],*bounds[2:]),context[2:],scale)
        digest=hashlib.sha256(VERSION.encode('ascii')+kind.encode('ascii')+repr(relative).encode('ascii')+identity.encode('ascii')+png.encode('ascii'))
        reference=digest.hexdigest()
        if reference in self.entries:
            self.entries.move_to_end(reference)
        else:
            if pixels>MAX_CACHED_PIXELS or len(png)>MAX_CACHED_PNG_TEXT: return None
            while self.entries and (len(self.entries)>=128 or self.pixels+pixels>MAX_CACHED_PIXELS
                                    or self.encoded_chars+len(png)>MAX_CACHED_PNG_TEXT):
                _,old=self.entries.popitem(last=False)
                self.pixels-=old[4]
                self.encoded_chars-=len(old[2])
            self.entries[reference]=(relative,identity,png,scale,pixels,kind)
            self.pixels+=pixels
            self.encoded_chars+=len(png)
        return reference
    def resolve(self,image,region,check=None):
        entry=self.entries.get(region.get('cleaningMaskRef'))
        if entry is None: return None
        relative,identity,png,scale,_,kind=entry
        bounds=tuple(region['letteringBounds'])
        try: clipped,context=bounded_geometry(image,bounds)
        except AllocationLimit: return None
        if clipped!=bounds: return None
        core=tuple(region[key] for key in ('x','y','width','height'))
        current=(tuple(core[i]-context[i] for i in (0,1))+core[2:],
                 (bounds[0]-context[0],bounds[1]-context[1],*bounds[2:]),context[2:],scale)
        if current!=relative or context_digest(image,context,check)!=identity: return None
        try:
            shape=((bounds[3]+scale-1)//scale,(bounds[2]+scale-1)//scale)
            if not png_header(png,shape): return None
            encoded=base64.b64decode(png,validate=True)
            if len(encoded)>MAX_PNG_BYTES: return None
            labels=cv2.imdecode(np.frombuffer(encoded,np.uint8),cv2.IMREAD_UNCHANGED)
            if (labels is None or labels.dtype!=np.uint8 or labels.shape!=shape
                    or labels.size>MAX_MASK_PIXELS or np.any(labels>5)): return None
            self.entries.move_to_end(region['cleaningMaskRef'])
            return labels,scale,kind
        except (ValueError,cv2.error): return None
