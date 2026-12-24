"""Generic display-lettering geometry checks; no publication-specific expectations."""
import numpy as np
import cv2
import lettering


def check():
    # An invalid main colour cannot be rescued by accent palettes; do not scan those palettes.
    original_hysteresis = lettering.colour_hysteresis
    planes = []
    try:
        def count_planes(distance):
            planes.append(distance.shape)
            return original_hysteresis(distance)
        lettering.colour_hysteresis = count_planes
        blank = np.full((180, 500, 3), (100, 170, 230), np.uint8)
        assert lettering.recover(blank, (60, 60, 360, 50), (60, 60, 360, 50), 50, [100, 170, 230], None) is None
        assert len(planes) == 1, 'An unqualified main colour must stop before full-frame accent scans'
    finally: lettering.colour_hysteresis = original_hysteresis
    distance=np.full((12,20),50.,np.float32)
    distance[2:7,2:5]=5
    distance[2:7,5:9]=15
    distance[2:7,13:17]=15
    mask=lettering.colour_hysteresis(distance)
    assert mask[4,8] and not mask[4,14], 'Grow weak colour only when connected to a strict seed'
    assert not mask[0].any() and not mask[-1].any()
    glyphs=np.zeros((150,50),np.uint8)
    for y in (5,45,85,125):glyphs[y:y+20,10:40]=1
    a,b=lettering.component_splits(glyphs,True)
    assert (a,b)==(105,45), (a,b)
    assert not np.any(glyphs[a-1]&glyphs[a]) and not np.any(glyphs[b-1]&glyphs[b])
    disk=np.zeros((100,100),np.uint8);cv2.circle(disk,(50,50),40,1,-1)
    ring=disk.copy();cv2.circle(ring,(50,50),32,0,-1)
    assert lettering.stroke_interval(disk,80)[0]>.5
    lo,hi=lettering.stroke_interval(ring,80)
    assert lo<.12 and hi>.08, (lo,hi)
    import cleaning
    image=np.full((800,800,3),127,np.uint8)
    labels=np.zeros((100,600),np.uint8);labels[20:80,20:580:40]=1
    proposal=cleaning.glyph_plan(image,(100,200,600,100),labels)
    assert proposal.kind=='glyph' and len(proposal.tiles)==3
    x,y,rebuilt=cleaning.render(image,proposal,lambda source,mask:np.full_like(source,255))
    assert np.all(rebuilt[proposal.hole==0]==127) and np.all(rebuilt[proposal.hole!=0]==255)
    assert all(max(tile[2:4])<=512 for tile in proposal.tiles)
    ground=np.full((240,320,3),255,np.uint8);painted=ground.copy()
    owned=np.zeros((100,180),np.uint8)
    for x in range(10,170,30):owned[20:80,x:x+8]=1
    painted[50:150,60:240][owned!=0]=0
    erase=cleaning.glyph_plan(painted,(60,50,180,100),owned)
    clean=cleaning.crop(ground,erase.box).copy()
    assert lettering.erase_quality(painted,erase,clean)['accepted'], 'Flat-paper erase is a positive control'
    assert not lettering.erase_quality(painted,erase,cleaning.crop(painted,erase.box))['accepted'], 'Retained source strokes must fail'
    smear=clean.copy();smear[erase.hole!=0]=120
    assert not lettering.erase_quality(painted,erase,smear)['accepted'], 'A new grey smear must fail'
    import worker
    from types import SimpleNamespace
    known=[dict(x=20,y=20,width=50,height=150,text='ABCDE',
        titleSubstitution=dict(source='glyph-components',score=-.01,beamScore=-.01,**{'from':'ABCD','to':'ABCDE'}))]
    result=worker.process_image(np.full((220,220,3),255,np.uint8),'ja',known,SimpleNamespace(),
        lambda: (_ for _ in ()).throw(AssertionError('Inpaint-only must not recognize')),inpaint_only=True)
    assert len(result['regions'])==1 and result['regions'][0]['text']=='ABCDE', 'Inpaint must retain a verified title'
    original_recover=lettering.recover
    try:
        lettering.recover=lambda *args,**kwargs:None
        blank=np.full((220,220,3),255,np.uint8)
        hints=[dict(role='Title',height=40,colour=[0,0,0],stroke=[.05,.1],extent=[20,20,50,150])]
        retry=worker.recover_lettering(blank,known,hints,SimpleNamespace(),lambda:None)
        assert len(retry['regions'])==1 and retry['regions'][0]['titleUnreadable'], 'Re-read a prior verified title; abstain per group'
        from onnx_recognizer import Reading
        beam=Reading('ABCDE');beam.letters=[-.1,-.3]
        lettering.recover=lambda *args,**kwargs:dict(bounds=[20,20,50,150],core=glyphs,labels=glyphs,vertical=True,glyphHeight=40)
        held=dict(x=20,y=20,width=50,height=150,text='VWXYZ',recognitionScore=-.9,titleUnreadable=True)
        again,=worker.recover_lettering(blank,[held],hints,SimpleNamespace(),lambda:SimpleNamespace(
            recognize=lambda _:[beam,'ABC','CDE'],score_candidates=lambda *_:[-.01]))['regions']
        assert [again[key] for key in ('text','recognitionScore','titleUnreadable')]==['ABCDE',-.2,False], 'A second look tells how sure it was'
    finally:lettering.recover=original_recover
    print('PASS: seeded colour hysteresis, component-aligned splits, disk versus letter stroke')


if __name__=='__main__':check()
