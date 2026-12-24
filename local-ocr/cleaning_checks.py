"""Literal unit 9 proposal checks; no model/ONNX/Torch import or GPU work."""
import base64
import json
from pathlib import Path
import subprocess
import sys
import threading
import time
from types import SimpleNamespace
from unittest.mock import patch
import cv2
import numpy as np
cv2.setNumThreads(1)
sys.modules.setdefault('onnxruntime',SimpleNamespace(disable_telemetry_events=lambda:None))
import cleaning
sys.path.insert(0,str(Path(__file__).resolve().parent.parent / "tests"))
import qa_cleaning
import worker
from inpainter import Inpainter

def encoded(labels): return {'png':base64.b64encode(cv2.imencode('.png',labels)[1]).decode('ascii'),'scale':1}
def fake_page(h,w):
    y,x=np.indices((h,w),dtype=np.uint16)
    return np.stack((x%251,y%253,(x+y)%249),axis=2).astype(np.uint8)

def check_ownership_reaches_patch():
    page=np.full((80,220,3),(45,80,110),np.uint8)
    support=np.zeros((80,220),np.uint8)
    for x in (20,85,150):
        support[24:56,x:x+24]=1
    page[support!=0]=(230,240,250)
    original=page.copy()
    detector=SimpleNamespace(frame_segmentation=(support.astype(np.float32)*.9,220,80),
        detect=lambda image,**kwargs:[dict(x=10,y=10,width=200,height=60,vertical=False)])
    recognizer=SimpleNamespace(recognize=lambda crops:['日本語'])
    events=[];plans=[];inputs=[]
    class CapturingInpainter(Inpainter):
        def __init__(self): pass
        def inpaint(self,image,mask):
            inputs.append((image.copy(),mask.copy()))
            return np.full_like(image,17)
        def clean_patch(self,image,proposal,check=None):
            plans.append(proposal)
            return super().clean_patch(image,proposal,check)
    model=CapturingInpainter()
    def finish(image,regions):
        worker.attach_inpainting(image,regions,model,{},mask_cache=detector.cleaning_cache)
    with patch('ownership.ownership_mask',return_value=None), \
         patch.object(worker,'split_chart_regions',side_effect=lambda image,regions:regions), \
         patch.object(worker,'visual_regions',side_effect=lambda image,regions,**_:regions), \
         patch.object(worker,'recognition_images',return_value=[None]):
        reply=worker.process_image(page,'ja',None,detector,lambda:recognizer,
              progress=True,emit=lambda event:events.append(json.loads(json.dumps(event))),
              finish=finish,cleaning_masks=True)
    region=reply['regions'][0]
    assert region['maskKind']=='rect' and 'ownership' not in region
    assert events[-1]['recognized'][0]['cleaningMaskRef']==region['cleaningMaskRef']
    assert region['cleaning']['maskKind']=='rect' and region['cleaning']['fallback']=='seg-unverified'
    assert len(plans)==len(inputs)==1
    plan=plans[0]
    assert plan.box==(3,3,214,74) and plan.dilation==0
    assert np.all(plan.hole==255), 'A seg candidate without scoring and protected-art proof falls back to a rectangle.'
    px,py=region['inpaint']['x'],region['inpaint']['y']
    patch_bgr=cv2.imdecode(np.frombuffer(base64.b64decode(region['inpaint']['png']),np.uint8),cv2.IMREAD_COLOR)
    assert (px,py)==(3,3) and np.array_equal(patch_bgr[plan.hole==0],page[3:77,3:217][plan.hole==0])
    assert np.all(patch_bgr[24-3:56-3,20-3:44-3]==17)
    assert np.array_equal(inputs[0][1][3:77,3:217],plan.hole)
    assert np.array_equal(page,original) and np.array_equal(inputs[0][0],original)

    # The C# bridge sends only the core and scalar reference on a later request.
    deferred=[{key:region[key] for key in ('x','y','width','height','text','cleaningMaskRef')}]
    later=worker.process_image(page,'en',deferred,detector,lambda:None,
                               inpaint_only=True,finish=finish)['regions'][0]
    assert later['cleaningMaskRef']==region['cleaningMaskRef'] and later['cleaning']['maskKind']=='rect'
    assert later['cleaning']['fallback']=='seg-unverified'
    assert len(plans)==len(inputs)==2 and plans[1].box==(3,3,214,74)
    assert plans[1].dilation==0 and np.all(plans[1].hole==255)
    assert np.array_equal(inputs[1][1][3:77,3:217],plans[1].hole)
    later_bgr=cv2.imdecode(np.frombuffer(base64.b64decode(later['inpaint']['png']),np.uint8),cv2.IMREAD_COLOR)
    assert np.array_equal(later_bgr[plans[1].hole==0],page[3:77,3:217][plans[1].hole==0])
    assert np.array_equal(page,original) and np.array_equal(inputs[1][0],original)

    # Fallback still honors known protected boxes; a missing reference has no
    # candidate to reject and reports the ordinary rectangle path.
    item=dict(deferred[0]); item['letteringBounds']=region['letteringBounds']; item['needsPatch']=True
    worker.attach_inpainting(page,[item],model,{},mask_cache=detector.cleaning_cache,
                             protected=((20,24,6,5),))
    assert item['cleaning']['fallback']=='seg-unverified'
    assert np.all(plans[2].hole[21:26,17:23]==0)
    item=dict(deferred[0]); item.pop('cleaningMaskRef'); item['letteringBounds']=region['letteringBounds']; item['needsPatch']=True
    worker.attach_inpainting(page,[item],model,{},mask_cache=detector.cleaning_cache)
    assert item['cleaning']['maskKind']=='rect' and item['cleaning']['fallback'] is None


def check_drawing_survives_cleaning():
    page=np.full((80,220,3),170,np.uint8)  # grey ground, so that the box needs a patch
    support=np.zeros((80,220),np.uint8)
    for x in (20,85):
        support[24:56,x:x+24]=1
    page[support!=0]=0
    page[24:56,150:174]=0  # a letter the detector does not mark
    figure=np.zeros((80,220),bool)
    figure[40:80,197:207]=True  # reaches in from below the box
    figure[50:54,188:191]=True  # a detail of it that touches nothing
    page[figure]=30
    detector=SimpleNamespace(frame_segmentation=(support.astype(np.float32)*.9,220,80),
        detect=lambda image,**kwargs:[dict(x=10,y=10,width=200,height=60,vertical=False)])
    recognizer=SimpleNamespace(recognize=lambda crops:['日本語'])
    class Filler(Inpainter):
        def __init__(self): pass
        def inpaint(self,image,mask): return np.full_like(image,17)
    with patch('ownership.ownership_mask',return_value=None), \
         patch.object(worker,'split_chart_regions',side_effect=lambda image,regions:regions), \
         patch.object(worker,'visual_regions',side_effect=lambda image,regions,**_:regions), \
         patch.object(worker,'recognition_images',return_value=[None]):
        region=worker.process_image(page,'ja',None,detector,lambda:recognizer,cleaning_masks=True,
            finish=lambda image,regions:worker.attach_inpainting(image,regions,Filler(),{},
                                                                 mask_cache=detector.cleaning_cache))['regions'][0]
    art=region['inpaint']
    after=page.copy()
    cut=cv2.imdecode(np.frombuffer(base64.b64decode(art['png']),np.uint8),cv2.IMREAD_COLOR)
    after[art['y']:art['y']+cut.shape[0],art['x']:art['x']+cut.shape[1]]=cut
    assert np.array_equal(after[figure],page[figure]), 'A drawing in the lettering box must survive cleaning.'
    assert np.all(after[24:56,20:44]==17) and np.all(after[24:56,85:109]==17)
    assert np.all(after[24:56,150:174]==17), 'An unmarked letter that stands free must still be erased.'


def check_missed_letters_are_still_erased():
    page=np.full((120,100,3),255,np.uint8)
    letters=np.zeros((120,100),bool)
    letters[40:60,40:60]=letters[70:90,40:60]=True
    page[letters]=0
    page[:8]=0  # a line across the box
    page[8:24,42:58]=0  # a letter the detector missed, in the marked column and touching that line
    curve=(np.arange(100,120),np.arange(40,60))  # a thin stroke of a drawing in the same column
    page[curve]=0
    hole=cleaning.plan(page,(0,0,100,120),letters=letters,glyph=20).hole
    assert np.all(hole[8:24,42:58]), 'A letter missed in a marked column must still be erased.'
    assert not hole[:8].any() and not hole[curve].any(), 'A line across the box and a thin curve must stay.'


def check_line_cut_by_letters_is_erased():
    page=np.full((80,200,3),255,np.uint8)
    letters=np.zeros((80,200),bool)
    for x in range(10,190,30): letters[40:76,x:x+18]=True
    page[letters]=0
    page[72:74]=0  # a page edge the letters stand on
    page[4:6]=0    # a border above them
    hole=cleaning.plan(page,(0,0,200,80),letters=letters,glyph=30,vertical=False).hole
    assert np.all(hole[72:74]), 'A line that letters cut into dashes goes with them.'
    assert not hole[4:6].any(), 'A line that is free of letters must stay.'


def check_unmarked_lettering_is_erased():
    page=np.full((80,220,3),170,np.uint8)
    support=np.zeros((80,220),np.uint8)
    for x in (40,100,160): page[:,x:x+10]=0  # strokes that run into the drawing around the box, as a title on art does
    page[36:44,70:78]=0
    support[36:44,70:78]=1  # all that the detector marks
    detector=SimpleNamespace(frame_segmentation=(support.astype(np.float32)*.9,220,80),
        detect=lambda image,**kwargs:[dict(x=10,y=10,width=200,height=60,vertical=False)])
    class Filler(Inpainter):
        def __init__(self): pass
        def inpaint(self,image,mask): return np.full_like(image,17)
    with patch('ownership.ownership_mask',return_value=None), \
         patch.object(worker,'split_chart_regions',side_effect=lambda image,regions:regions), \
         patch.object(worker,'visual_regions',side_effect=lambda image,regions,**_:regions), \
         patch.object(worker,'recognition_images',return_value=[None]):
        region=worker.process_image(page,'ja',None,detector,lambda:SimpleNamespace(recognize=lambda crops:['日本語']),
            cleaning_masks=True,finish=lambda image,regions:worker.attach_inpainting(image,regions,Filler(),{},
                                                                                   mask_cache=detector.cleaning_cache))['regions'][0]
    cut=cv2.imdecode(np.frombuffer(base64.b64decode(region['inpaint']['png']),np.uint8),cv2.IMREAD_COLOR)
    assert np.all(cut[10:50,35:145]==17), 'Lettering the detector hardly marks is erased whole, not kept as a drawing.'


def check_segmentation_cleaning():
    page=np.zeros((9,14,3),np.uint8)
    page[4,4:8]=200
    probability=np.zeros((9,14),np.float32)
    probability[4,4]=.9;probability[4,5]=.5
    protected=np.zeros((9,14),np.uint8);protected[4,7]=1
    expected=np.zeros((9,14),np.uint8);expected[4,4]=1;expected[4,5:7]=4;expected[4,7]=5
    assert np.array_equal(cleaning.segmentation_mask(page,probability,protected,1),expected)
    empty=cleaning.segmentation_mask(page,np.zeros_like(probability),protected,1)
    assert empty[4,7]==5 and np.count_nonzero(empty)==1
    proposal=qa_cleaning.plan(page,(0,0,14,9),empty,mask_kind='seg')
    assert proposal is None, 'An empty segmentation must not deliver a no-op patch.'
    assert cleaning.segmentation_mask(page,np.full_like(probability,np.nan),protected,1) is None
    assert qa_cleaning.plan(page,(0,0,14,9)).kind=='rect'
    # Thin confident strokes and a broader low-confidence halo must not make
    # the native-resolution decision use the halo's width as the stroke width.
    frame=np.zeros((1200,1600,3),np.uint8)
    region=frame[400:460,200:1100]
    probability=np.zeros((60,900),np.float32)
    for x in (150,400,650):
        region[15:45,x-1:x+3]=200
        probability[15:45,x:x+2]=.9
        probability[15:45,x-1]=probability[15:45,x+2]=.5
    labels=cleaning.segmentation_mask(region,probability,np.zeros_like(probability,dtype=np.uint8),1)
    assert np.count_nonzero(labels==1)==180 and np.count_nonzero(labels==4)==180
    proposal=qa_cleaning.plan(frame,(200,400,900,60),labels,mask_kind='seg')
    assert proposal.stroke==2 and proposal.working_stroke<2 and len(proposal.tiles)==2


def check_opaque_hole():
    page=np.zeros((17,17,3),np.uint8)
    labels=np.zeros((17,17),np.uint8);labels[8,8]=1;labels[8,9]=5
    proposal=qa_cleaning.plan(page,(0,0,17,17),labels,mask_kind='seg')
    assert proposal.dilation==2
    assert [float(proposal.alpha[8,x]) for x in (8,7,6,5,4,3)]==[1,1,1,.5,0,0]
    assert [int(proposal.hole[8,x]) for x in (8,7,6,5,4,3)]==[255,255,255,255,255,0]
    assert proposal.hole[8,9]==0 and proposal.alpha[8,9]==0
    def infer(image,mask):
        assert np.array_equal(mask,proposal.hole)
        return np.full_like(image,120)
    _,_,result=qa_cleaning.render(page,proposal,infer)
    assert [int(result[8,x,0]) for x in (8,7,6,5,4,3,9)]==[120,120,120,60,0,0,0]
    assert np.array_equal(result[proposal.hole==0],page[proposal.hole==0])


def check_contained_duplicate():
    page=np.full((100,100,3),80,np.uint8)
    main=dict(x=20,y=20,width=50,height=50,text='abcdef',needsPatch=True)
    duplicate=dict(x=30,y=30,width=10,height=10,text='bcd',needsPatch=True)
    neighbour=dict(x=60,y=30,width=10,height=10,text='xyz',needsPatch=True)
    plans=[]
    class Capture(Inpainter):
        def __init__(self): pass
        def clean_patch(self,image,proposal,check):
            plans.append(proposal)
            return super().clean_patch(image,proposal,check)
        def inpaint(self,image,mask): return np.full_like(image,17)
    worker.attach_inpainting(page,[main,duplicate,neighbour],Capture(),{})
    hole=plans[0].hole
    assert np.all(hole[16:26,16:26]==255), 'Contained repeated text must not punch a hole in the kept region.'
    assert np.all(hole[16:26,46:56]==0), 'Distinct overlapping text must remain protected.'
    main['passageId']='passage'
    plans.clear()
    worker.attach_inpainting(page,[main,duplicate],Capture(),{})
    assert np.all(plans[0].hole[16:26,16:26]==0), 'Passage members are not deduplicated.'


def check_overlapping_tile_masks():
    page=fake_page(12,20); original=page.copy()
    labels=np.zeros((7,12),np.uint8)
    labels[3,3]=labels[3,7]=1
    labels[3,5]=5
    proposal=qa_cleaning.plan(page,(2,2,12,7),labels,protected=((8,5,1,1),))
    expected=np.zeros((7,12),np.uint8)
    for x in (3,7):
        for y,radius in ((0,2),(1,3),(2,3),(3,4),(4,3),(5,3),(6,2)):
            expected[y,max(0,x-radius):min(12,x+radius+1)]=255
    expected[3,5:7]=0
    assert np.array_equal(proposal.hole,expected)
    proposal.tiles=((0,0,16,12,2,2,5,7),(2,0,16,12,7,2,7,7))
    calls=[]
    def infer(image,mask):
        tx=(0,2)[len(calls)]
        assert np.array_equal(image,original[:,tx:tx+16])
        tile_expected=np.zeros((12,16),np.uint8)
        tile_expected[2:9,2-tx:14-tx]=expected
        assert np.array_equal(mask,tile_expected)
        assert mask[5,5-tx]==255 and mask[5,9-tx]==255
        assert mask[5,7-tx]==0 and mask[5,8-tx]==0
        calls.append(tx)
        return np.full_like(image,16+len(calls))
    _,_,result=qa_cleaning.render(page,proposal,infer)
    assert calls==[0,2]
    assert np.all(result[3,3]==17) and np.all(result[3,7]==18)
    assert np.array_equal(result[proposal.hole==0],original[2:9,2:14][proposal.hole==0])
    assert np.array_equal(page,original)


def check_feathered_tile_split():
    page=np.zeros((1200,1600,3),np.uint8)
    labels=np.zeros((50,650),np.uint8)
    labels[20:22,10:310]=1;labels[20:22,315:615]=1
    proposal=qa_cleaning.plan(page,(200,300,650,50),labels)
    assert proposal.working_stroke<2 and proposal.fallback is None
    assert [(ox,oy,ow,oh) for _,_,_,_,ox,oy,ow,oh in proposal.tiles]==[(206,316,306,10),(512,316,307,10)]
    assert np.all(proposal.hole[20,10:615])
    assert proposal.alpha[20,312]==.5 and proposal.alpha[20,311]==proposal.alpha[20,313]==1
    assigned=np.zeros(proposal.hole.shape,np.uint8)
    for _,_,_,_,ox,oy,ow,oh in proposal.tiles:
        assigned[oy-300:oy-300+oh,ox-200:ox-200+ow]+=1
    assert np.all(assigned[proposal.hole!=0]==1)
    calls=[]
    def infer(image,mask):
        tx,ty,tw,th,*_=proposal.tiles[len(calls)]
        expected=np.zeros((th,tw),np.uint8)
        left,top=max(tx,200),max(ty,300)
        right,bottom=min(tx+tw,850),min(ty+th,350)
        expected[top-ty:bottom-ty,left-tx:right-tx]=proposal.hole[top-300:bottom-300,left-200:right-200]
        assert np.array_equal(mask,expected)
        calls.append(1)
        return np.full_like(image,120)
    _,_,result=qa_cleaning.render(page,proposal,infer)
    assert len(calls)==2 and np.all(result[proposal.alpha==1]==120)
    assert np.all(result[proposal.hole==0]==0)
    labels[20:22,310:315]=1
    joined=qa_cleaning.plan(page,(200,300,650,50),labels)
    assert not joined.tiles and joined.tile_reason=='no-glyph-gap'


def run(report_path=None,existing_checks=True):
    checks=[]
    check_drawing_survives_cleaning()
    checks.append('a drawing that reaches into the lettering box survives; unmarked free letters do not')
    check_missed_letters_are_still_erased()
    check_line_cut_by_letters_is_erased()
    checks.append('a line that letters cut into dashes is erased with them; a free line stays')
    check_unmarked_lettering_is_erased()
    checks.append('lettering the detector hardly marks is erased whole')
    checks.append('a missed letter in a marked column is erased beside a line across the box; a thin curve stays')
    # These are literal raster-distance expectations, not production outputs
    # reused as expected values. T19 specifies twice the ridge radius.
    for width,expected in ((1,2),(2,2),(3,4),(4,4),(5,6),(6,6),(7,8),(8,8)):
        bar=np.zeros((140,60),np.uint8);bar[10:130,20:20+width]=1
        assert qa_cleaning.stroke_p10(bar)==expected,(width,qa_cleaning.stroke_p10(bar))
        assert qa_cleaning.stroke_p10(bar.T)==expected
    yy,xx=np.indices((100,100));diagonal=(abs(xx-yy)<=1)&(xx>10)&(xx<90)&(yy>10)&(yy<90)
    assert abs(qa_cleaning.stroke_p10(diagonal)-2*np.sqrt(2))<0.00001
    layers=np.zeros((80,240),np.uint8)
    layers[10:16,20:220]=3;layers[16:20,20:220]=2;layers[20:40,20:220]=1
    assert qa_cleaning.outline_width(layers)==10
    assert qa_cleaning.outline_width(np.where(layers==3,0,layers).astype(np.uint8))==4
    assert qa_cleaning.stroke_p10(np.zeros((3,3),np.uint8)) is None
    assert qa_cleaning.outline_width(np.ones((3,3),np.uint8))==0
    checks.append('literal horizontal/vertical/diagonal ridge calibration and summed outline-layer widths')

    huge=np.broadcast_to(np.zeros((1,1,3),np.uint8),(10_000,10_000,3))
    with patch.object(cleaning,'protection',side_effect=AssertionError('allocated before limit')):
        for bounds in ((0,0,2001,2000),(3000,3000,1000,1000)):
            try: cleaning.plan(huge,bounds)
            except cleaning.AllocationLimit as error: assert str(error)=='native-context-budget'
            else: raise AssertionError('Over-budget native patch/context accepted')
    assert cleaning.bounded_geometry(huge[:2000,:2000],(0,0,2000,2000))[1]==(0,0,2000,2000)
    small=np.zeros((100,100,3),np.uint8)
    with patch.object(cleaning.np,'repeat',side_effect=AssertionError('unbounded scale repeat')):
        expanded=qa_cleaning.plan(small,(30,30,40,40),np.ones((1,1),np.uint8),scale=1_000_000_000)
        assert expanded.hole.shape==(40,40)
    item=dict(x=30,y=30,width=40,height=40,letteringBounds=[30,30,40,40])
    masks=cleaning.MaskCache();support=np.ones((40,40),np.uint8)
    reference=masks.remember(small,item,encoded(support));item['cleaningMaskRef']=reference
    valid=masks.entries[reference];raw=bytearray(base64.b64decode(valid[2]));raw[16:20]=(1_000_000).to_bytes(4,'big')
    bad=base64.b64encode(raw).decode('ascii');masks.entries[reference]=(*valid[:2],bad,*valid[3:])
    with patch.object(cleaning.cv2,'imdecode',side_effect=AssertionError('decoded invalid dimensions')):
        assert masks.resolve(small,item) is None
        assert masks.remember(small,item,{'png':bad,'scale':1}) is None
    checks.append('native/context limit before allocation, exact cap, extreme-stride bounded expansion, PNG IHDR before decode')

    page=fake_page(20,20)
    model=Inpainter.__new__(Inpainter)
    model.inpaint=lambda image,mask:np.full_like(image,120)
    for box,expected in [((-4,-3,10,9),(0,0,6,6)),((17,16,9,9),(17,16,3,4)),
                         ((-2,7,8,6),(0,7,6,6)),((7,-2,6,8),(7,0,6,6)),
                         ((7,17,6,8),(7,17,6,3)),((17,7,8,6),(17,7,3,6))]:
        x,y,result=model.clean_patch(page,cleaning.plan(page,box))
        assert (x,y,result.shape[1],result.shape[0])==expected,(box,result.shape)
    assert cleaning.plan(page,(-8,-8,2,2)) is None
    checks.append('all-edge literal clip and far-edge preservation')

    page=np.zeros((200,200,3),np.uint8)
    labels=np.zeros((40,40),np.uint8); labels[15:25,15:25]=1; labels[17:20,17:20]=5
    proposal=qa_cleaning.plan(page,(40,40,40,40),labels,protected=((64,55,2,10),),measured_outline=8)
    assert proposal.dilation==2 and proposal.hole[18,18]==0 and proposal.hole[16,25]==0
    _,_,result=qa_cleaning.render(page,proposal,lambda a,b:np.full_like(a,120))
    assert result[15,16,0]==result[14,16,0]==result[13,16,0]==120
    assert result[12,16,0]==60 and result[11,16,0]==0 and proposal.hole[10,16]==0
    assert np.array_equal(result[proposal.hole==0],page[40:80,40:80][proposal.hole==0])
    assert qa_cleaning.plan(page,(40,40,40,40),labels,measured_outline=12).dilation==3
    checks.append('glyph dilation2/quarter outline, label5/external protection, literal feather, outside exact')

    page=fake_page(1200,1600)
    labels=np.zeros((90,1100),np.uint8)
    for x in (20,360,700,1040): labels[20:70,x:x+3]=1
    proposal=qa_cleaning.plan(page,(200,300,1100,90),labels)
    assert len(proposal.tiles)==4 and proposal.fallback is None
    for tx,ty,tw,th,ox,oy,ow,oh in proposal.tiles:
        assert tw==th==512 and min(ox-tx,oy-ty,tx+tw-ox-ow,ty+th-oy-oh)>=96
    fallback=qa_cleaning.plan(page,(200,300,1100,90),labels,remaining_tiles=3)
    assert not fallback.tiles and fallback.fallback=='tile-budget' and fallback.tile_reason=='view-cap'
    thick=np.zeros_like(labels)
    for x in (20,360,700,1040): thick[20:70,x:x+32]=1
    assert not qa_cleaning.plan(page,(200,300,1100,90),thick).tiles
    scale=512/max(cleaning.context_box((200,300,1100,90),1600,1200)[2:])
    with patch.object(qa_cleaning,'stroke_p10',return_value=2/scale):
        assert not qa_cleaning.plan(page,(200,300,1100,90),labels).tiles
    original=page.copy(); calls=[]
    def infer(image,mask):
        calls.append(image.copy())
        assert any(np.array_equal(image,original[ty:ty+th,tx:tx+tw]) for tx,ty,tw,th,*_ in proposal.tiles)
        return np.full_like(image,17+len(calls))
    qa_cleaning.render(page,proposal,infer)
    assert len(calls)==4 and np.array_equal(page,original)
    checks.append('thin-only branch, exact2px boundary, native512 context96, region4, remaining-view cap, original tile reads')
    check_overlapping_tile_masks()
    checks.append('overlapping tiles mask every visible glyph group, preserve protected pixels, composite only their own output')
    check_feathered_tile_split()
    checks.append('feather-joined hole splits at opaque gap, covers every hole pixel once, true opaque join does not split')

    continuous=np.zeros_like(labels);continuous[40:43,20:700]=1
    no_gap=qa_cleaning.plan(page,(200,300,1100,90),continuous)
    assert not no_gap.tiles and no_gap.fallback=='tile-no-glyph-gap' and no_gap.tile_reason=='no-glyph-gap'
    edge=qa_cleaning.plan(page,(0,0,1100,90),labels)
    assert not edge.tiles and edge.fallback=='tile-edge-context' and edge.tile_reason=='edge-context'
    support=np.zeros((90,1500),np.uint8)
    for left in (20,360,700,1040,1380):support[20:70,left:left+3]=1
    over=qa_cleaning.plan(np.zeros((1200,2000,3),np.uint8),(200,300,1500,90),support)
    assert not over.tiles and over.fallback=='tile-budget' and over.tile_reason=='region-cap'
    threshold_page=np.zeros((1024,1024,3),np.uint8)
    threshold=np.zeros((90,900),np.uint8)
    for left in (60,400,740):threshold[20:70,left:left+4]=1
    exact=qa_cleaning.plan(threshold_page,(62,400,900,90),threshold)
    assert exact.stroke==4 and exact.working_stroke==2 and not exact.tiles
    thin=threshold.copy()
    for left in (60,400,740):thin[20:70,left+2:left+4]=0
    assert len(qa_cleaning.plan(threshold_page,(62,400,900,90),thin).tiles)==3
    checks.append('literal non-mocked2px tile boundary and precise no-gap, edge-context, region/view-cap reasons')

    region={'x':220,'y':320,'width':760,'height':50,'text':'字'}
    worker.classify_patch_need(page,[region]); bx,by,bw,bh=region['letteringBounds']
    mask=np.zeros((bh,bw),np.uint8);mask[10:40,10:15]=1
    cache=cleaning.MaskCache();reference=cache.remember(page,region,encoded(mask));region['cleaningMaskRef']=reference
    assert cache.resolve(page,region) is not None
    changed=page.copy();context=cleaning.context_box(region['letteringBounds'],1600,1200)
    changed[context[1]+1,context[0]+1]^=255
    assert cache.resolve(changed,region) is None
    before=qa_cleaning.plan(page,region['letteringBounds'],mask).key(page)
    assert before!=qa_cleaning.plan(changed,region['letteringBounds'],mask).key(changed)
    mask2=mask.copy();mask2[30:35,30:35]=1
    assert before!=qa_cleaning.plan(page,region['letteringBounds'],mask2).key(page)
    assert before==qa_cleaning.plan(page,region['letteringBounds'],mask).key(page)
    assert worker.reconcile_known_regions([], [region],1600,1200)[0][0]['cleaningMaskRef']==reference
    checks.append('same-input hit, context-only miss, mask-only miss, scalar deferred known reference')

    # Unverified masks use the actual rectangle path, with one bounded context each.
    large=fake_page(2400,1600);regions=[];masks=cleaning.MaskCache();plans=[]
    for top in (300,1000,1700):
        item=dict(x=200,y=top,width=1100,height=90,text='字')
        worker.classify_patch_need(large,[item]);item['needsPatch']=True
        _,_,w,h=item['letteringBounds'];support=np.zeros((h,w),np.uint8)
        for left in (25,365,705,1045):support[25:75,left:left+3]=1
        item['cleaningMaskRef']=masks.remember(large,item,encoded(support));regions.append(item)
    class Planned(Inpainter):
        def __init__(self): pass
        def clean_patch(self,image,proposal,check):
            plans.append(proposal);return super().clean_patch(image,proposal,check)
        def inpaint(self,image,mask): return image.copy()
    worker.attach_inpainting(large,regions,Planned(),{},mask_cache=masks)
    assert [len(p.tiles) for p in plans]==[0,0,0]
    assert all(p.kind=='rect' for p in plans)
    small=np.zeros((800,800,3),np.uint8);bounded=cleaning.MaskCache();support=np.ones((256,256),np.uint8)
    ownership_png=encoded(support);items=[]
    for offset in range(15):
        item=dict(x=offset,y=20,width=256,height=256,letteringBounds=[offset,20,256,256])
        item['cleaningMaskRef']=bounded.remember(small,item,ownership_png);items.append(item)
    assert bounded.pixels==983_040
    assert bounded.remember(small,items[0],ownership_png)==items[0]['cleaningMaskRef']
    current=[]
    for offset in (15,16):
        item=dict(x=offset,y=20,width=256,height=256,letteringBounds=[offset,20,256,256])
        item['cleaningMaskRef']=bounded.remember(small,item,ownership_png);current.append(item)
    assert len(bounded.entries)==16 and bounded.pixels==1_048_576
    assert bounded.encoded_chars==16*len(ownership_png['png'])
    assert bounded.resolve(small,items[0]) is not None and bounded.resolve(small,items[1]) is None
    assert all(bounded.resolve(small,item) is not None for item in current), \
        'Evict old masks individually without losing a reference already emitted for this view.'
    checks.append('real rectangle inference and LRU preserves current references across the1,048,576-pixel cache cap')

    events=[];detector=SimpleNamespace(detect=lambda image,**kwargs:[dict(x=20,y=20,width=25,height=25)])
    def ownership(image,regions,candidates,detector,used=0,stop=None,cleaning_masks=False,style_support=False):
        for item in candidates:
            _,_,w,h=item['letteringBounds']; labels=np.zeros((h,w),np.uint8);labels[8:15,8:15]=1
            item['ownership']=encoded(labels);item['_cleaningMask']=encoded(labels);item['maskKind']='seg'
        return used+100
    with patch.object(worker,'attach_ownership',side_effect=ownership),\
         patch.object(worker,'split_chart_regions',side_effect=lambda image,regions:regions),\
         patch.object(worker,'visual_regions',side_effect=lambda image,regions,**_:regions),\
         patch.object(worker,'recognition_images',return_value=[None]):
        reply=worker.process_image(np.full((100,100,3),90,np.uint8),'ja',None,detector,
              lambda:SimpleNamespace(recognize=lambda crops:['字']),True,events.append,cleaning_masks=True)
    assert 'ownership' not in reply['regions'][0]
    assert events[-1]['recognized'][0]['cleaningMaskRef']==reply['regions'][0]['cleaningMaskRef']
    checks.append('cleaning independent from styling, progressive scalar reference, ownership transport absent')
    check_ownership_reaches_patch()
    check_segmentation_cleaning()
    check_opaque_hole()
    check_contained_duplicate()
    checks.append('segmentation independent of unknown ownership, progressive reference, halo, protection and exact outside pixels')
    from check_inpainter_channels import check_inpainter_channels
    check_inpainter_channels()
    checks.append('LaMa RGB input and BGR output preserve outside-hole pixels')

    stop=threading.Event();stop.set()
    try: worker.attach_inpainting(page,[region],model,{},stop,cache)
    except worker.Cancelled: pass
    else: raise AssertionError('Cancellation swallowed')
    stop.clear()
    def canceled_infer(image,mask): stop.set();return image.copy()
    def check():
        if stop.is_set():raise worker.Cancelled()
    try: qa_cleaning.render(page,proposal,canceled_infer,check)
    except worker.Cancelled: pass
    else: raise AssertionError('Tile cancellation swallowed')
    checks.append('cancellation before request and immediately after tile')

    class Legacy(Inpainter):
        def __init__(self): pass
        def inpaint(self,image,mask): return np.zeros_like(image)
    region=dict(x=50,y=50,width=20,height=20,text='字',needsPatch=True)
    worker.attach_inpainting(np.full((100,100,3),80,np.uint8),[region],Legacy(),{})
    assert set(region['inpaint'])=={'x','y','png'} and region['inpaint']['x']==46 and region['inpaint']['y']==46
    bad=dict(x=2000,y=2000,width=2000,height=2000,text='kept text',needsPatch=True)
    good=dict(x=50,y=50,width=20,height=20,text='kept text',needsPatch=True)
    with patch.object(worker,'over_art',side_effect=AssertionError('unnecessary classification')):
        worker.attach_inpainting(huge,[bad,good],Legacy(),{},diagnostics=True)
    assert bad['text']=='kept text' and bad['patchMissing']=='inference-failed' and bad['cleaningFailure']=='native-context-budget'
    assert 'inpaint' in good and set(good['inpaint'])=={'x','y','png'}
    assert good['cleaning']['version']=='lama-11d30fbb3000/cleaning-v7-opaque-gap-native512'
    assert len(good['cleaning']['maskSha256'])==64
    checks.append('real per-crop planning and exact x/y/png payload unchanged')

    code="import sys;from types import SimpleNamespace;sys.modules['onnxruntime']=SimpleNamespace(disable_telemetry_events=lambda:None);import worker,numpy as np;owner=worker.Inpainting('absent','cpu');owner.finish(np.zeros((8,8,3),np.uint8),[dict(needsPatch=True)],False);assert 'inpainter' not in sys.modules;assert 'torch' not in sys.modules"
    subprocess.run([sys.executable,'-c',code],cwd=Path(__file__).parent,check=True,capture_output=True)
    checks.append('off-mode fresh-process no inpainter or torch import')
    # Existing frozen transport/lifecycle assertions execute unchanged against the proposal.
    if existing_checks:
        import check as existing
        existing.check_patch_outcomes()
        existing.check_inpaint_only()
        checks.append('existing frozen patch-outcomes and inpaint-only checks unchanged')
    durations=[]
    for _ in range(6):
        start=time.perf_counter();qa_cleaning.plan(page,(200,300,1100,90),labels);durations.append((time.perf_counter()-start)*1000)
    assert float(np.percentile(durations,95))<=50, durations
    report=dict(passed=checks,count=len(checks),planningMilliseconds=durations,planningP95BudgetMs=50,modelsLoaded=False,gpuUsed=False)
    if report_path is not None:
        Path(report_path).write_text(json.dumps(report,indent=2)+'\n',encoding='utf8')
    print(json.dumps(report))

if __name__=='__main__':run(Path(__file__).parent/'synthetic-check-results.json')
