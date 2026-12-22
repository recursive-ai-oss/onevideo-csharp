namespace RecursiveAI.OneVideo.Tests.Av1.PostFilter;

/// <summary>
/// Film grain cases made with ffmpeg as a black box: a generated pattern encoded with libaom and a film grain table,
/// decoded without grain (the input, gzipped) and with it (the SHA-256 of the output; two decoders agreed on it).
/// </summary>
internal static class FilmGrainCases
{
    public static readonly (string Json, string Input, string Sha256)[] All =
    [
        (
            """
            {"width":65,"height":34,"depth":8,"mono":false,"matrix":2,"frames":[{"apply_grain":1,"grain_seed":17446,"num_y_points":2,"point_y_value":[30,225],"point_y_scaling":[0,182],"chroma_scaling_from_luma":0,"num_cb_points":3,"point_cb_value":[24,26,202],"point_cb_scaling":[255,0,255],"num_cr_points":1,"point_cr_value":[171],"point_cr_scaling":[0],"grain_scaling_minus_8":2,"ar_coeff_lag":3,"ar_coeffs_y_plus_128":[146,163,2,86,28,176,53,79,158,25,211,160,194,68,229,35,134,79,56,147,66,87,164,247],"ar_coeffs_cb_plus_128":[165,13,210,161,124,122,176,214,17,205,76,26,173,34,95,32,184,26,220,251,7,239,50,106,71],"ar_coeffs_cr_plus_128":[167,129,12,156,17,49,170,85,114,146,3,61,190,43,236,46,190,151,238,223,42,119,90,70,104],"ar_coeff_shift_minus_6":1,"grain_scale_shift":1,"cb_mult":215,"cb_luma_mult":66,"cb_offset":296,"cr_mult":105,"cr_luma_mult":45,"cr_offset":100,"overlap_flag":0,"clip_to_restricted_range":1,"zero_bit":0,"obu_forbidden_bit":0,"obu_type":2,"obu_extension_flag":0,"obu_has_size_field":1,"obu_reserved_1bit":0,"obu_size":0,"seq_profile":0,"still_picture":0,"reduced_still_picture_header":0,"timing_info_present_flag":0,"initial_display_delay_present_flag":0,"operating_points_cnt_minus_1":0,"operating_point_idc":[0],"seq_level_idx":[0],"frame_width_bits_minus_1":6,"frame_height_bits_minus_1":5,"max_frame_width_minus_1":64,"max_frame_height_minus_1":33,"frame_id_numbers_present_flag":0,"use_128x128_superblock":0,"enable_filter_intra":1,"enable_intra_edge_filter":1,"enable_interintra_compound":0,"enable_masked_compound":1,"enable_warped_motion":1,"enable_dual_filter":0,"enable_order_hint":1,"enable_jnt_comp":0,"enable_ref_frame_mvs":1,"seq_choose_screen_content_tools":1,"seq_choose_integer_mv":1,"order_hint_bits_minus_1":6,"enable_superres":0,"enable_cdef":1,"enable_restoration":1,"high_bitdepth":0,"mono_chrome":0,"color_description_present_flag":0,"color_range":0,"chroma_sample_position":0,"separate_uv_delta_q":0,"film_grain_params_present":1,"trailing_one_bit":1,"trailing_zero_bit":0,"show_existing_frame":0,"frame_type":0,"show_frame":1,"disable_cdf_update":0,"allow_screen_content_tools":1,"force_integer_mv":0,"frame_size_override_flag":0,"order_hint":0,"render_and_frame_size_different":0,"allow_intrabc":0,"disable_frame_end_update_cdf":0,"uniform_tile_spacing_flag":1,"tile_cols_log2":0,"base_q_idx":80,"delta_q_y_dc.delta_coded":0,"delta_q_u_dc.delta_coded":0,"delta_q_u_ac.delta_coded":0,"using_qmatrix":0,"segmentation_enabled":0,"delta_q_present":0,"loop_filter_level":[2,2,4,0],"loop_filter_sharpness":0,"loop_filter_delta_enabled":1,"loop_filter_delta_update":0,"cdef_damping_minus_3":1,"cdef_bits":0,"cdef_y_pri_strength":[0],"cdef_y_sec_strength":[2],"cdef_uv_pri_strength":[0],"cdef_uv_sec_strength":[2],"lr_type":[0,0,0],"tx_mode":2,"reduced_tx_set":0}]}
            """,
            "H4sIAAAAAAAC/+2SW08TQRzFv4OXakw0fVKJL/ACiVYxPqBChBaLgNradrdb2263FrCFFpteFnrj0t2Wdum29EYligo0pNHEBBMv"
                + "oE8GTYxC4qsBTDR+AWd2bVeJiYnyguFkLtns75yZ/8w0NvKSyWS0oGVBVYIMgu5W1PjvAYc4icXiakGnBYkEHRZUW9F/EwAPDgbA"
                + "+ecA+A2t/Cz44Td0g4kLoOlDYugs9+qKH3bo5/pPfujlu0wmBl5QgLi8Ohw5Kz+IhF1wVn7gV4e72KoArgEr36orFQAvF8A1oQJY"
                + "BBdA01sVsLmEyhluKqEcsMVnwCX8eo2c9zfXyG9j8zXyq//lQ+IDOP3dU94J2AnYCdgJ2LKAd+9X3miaJSclEsmBvXt272r89nn9"
                + "05fXTxefv3iez08Wpt4m00mr1YybjLhWpbqm7J5MZ7L5sTBNU2NDIaAPKSZs7bEYAYAhCKoxpTK0b3w0QgF5/EG/c5nta5Uq1Q3n"
                + "lDiGouqzF7DwZQPCwv/ytjZPG6Lurcdsx+sM+AlDZ4P2tPRGS5U929wdko/JNSOXai4Fr1oaLraeqZXKJDrVFay+qV1+DL8sNUco"
                + "ALS317SfV3adMnbX1+nxer2iFZPILM219mxL17AGAGEAhBQ2rbS5U3WmRa5XSzHlySbjsAJRxf2aCCXv6PB1qJRWq/VmF2EiCBzV"
                + "oghiSSXZ5EQsTNEU5QwEAj6FDRBdBGEmTCiKIigE2IkYrIIKBAGhsJYBQov+SCgDwWDA/ycgsD2AAtBX5uDRo0eqXHSEHh0lLLgZ"
                + "L31cXV15Jtov2icqgDdx249ievS6e4D0em/Zex02ezTFMPGYRqVSKiCQ86FmsITT6yZDPo/d5XIFx+JxhgGL6ohCKFMqRvszuSFs"
                + "cJAceVBIDd5hk9EEMx4vxlhTOryWLU2mHz3tMzzsHbnvLEbcMwu0o5hOzcWK09fYRVa9liuV7j9ZGEnM2ZxBz/xEYeZlbGp2epwB"
                + "QDaxFH0AgMn0wmO7odTjZ73zEdfsq4hj7nZyGgBIYimmXs/lwR4c+XQE80+Qo/emcr47hUwocTfGzEUTRJZaz7FsxqczGvTXPd4B"
                + "knQ7bvU7HEOJeDxOWcDB6TYqgM5DkgOkhwfGIQBekBbdyFcS3CRJenlgmOEB7Z8AoG0BfAdn7pC+BA0AAA==",
            "36BAC769D648B0668D4EB06934D1EFEF25C696D785461B2F6BA8A7AC58A35D6B"),
        (
            """
            {"width":64,"height":33,"depth":10,"mono":false,"matrix":2,"frames":[{"apply_grain":1,"grain_seed":34626,"num_y_points":10,"point_y_value":[63,69,70,116,118,179,187,188,203,230],"point_y_scaling":[0,0,171,163,0,0,255,0,255,221],"chroma_scaling_from_luma":0,"num_cb_points":9,"point_cb_value":[67,99,114,121,152,165,181,189,214],"point_cb_scaling":[2,33,147,0,0,255,255,255,255],"num_cr_points":7,"point_cr_value":[41,77,83,150,208,248,251],"point_cr_scaling":[244,0,255,0,255,255,0],"grain_scaling_minus_8":3,"ar_coeff_lag":1,"ar_coeffs_y_plus_128":[115,104,121,125],"ar_coeffs_cb_plus_128":[118,127,138,107,141],"ar_coeffs_cr_plus_128":[105,167,152,123,99],"ar_coeff_shift_minus_6":1,"grain_scale_shift":0,"cb_mult":100,"cb_luma_mult":242,"cb_offset":46,"cr_mult":131,"cr_luma_mult":57,"cr_offset":163,"overlap_flag":1,"clip_to_restricted_range":0,"obu_forbidden_bit":0,"obu_type":2,"obu_extension_flag":0,"obu_has_size_field":1,"obu_reserved_1bit":0,"obu_size":0,"seq_profile":0,"still_picture":0,"reduced_still_picture_header":0,"timing_info_present_flag":0,"initial_display_delay_present_flag":0,"operating_points_cnt_minus_1":0,"operating_point_idc":[0],"seq_level_idx":[0],"frame_width_bits_minus_1":5,"frame_height_bits_minus_1":5,"max_frame_width_minus_1":63,"max_frame_height_minus_1":32,"frame_id_numbers_present_flag":0,"use_128x128_superblock":0,"enable_filter_intra":1,"enable_intra_edge_filter":1,"enable_interintra_compound":0,"enable_masked_compound":1,"enable_warped_motion":1,"enable_dual_filter":0,"enable_order_hint":1,"enable_jnt_comp":0,"enable_ref_frame_mvs":1,"seq_choose_screen_content_tools":1,"seq_choose_integer_mv":1,"order_hint_bits_minus_1":6,"enable_superres":0,"enable_cdef":1,"enable_restoration":1,"high_bitdepth":1,"mono_chrome":0,"color_description_present_flag":0,"color_range":1,"chroma_sample_position":0,"separate_uv_delta_q":0,"film_grain_params_present":1,"trailing_one_bit":1,"trailing_zero_bit":0,"show_existing_frame":0,"frame_type":0,"show_frame":1,"disable_cdf_update":0,"allow_screen_content_tools":1,"force_integer_mv":0,"frame_size_override_flag":0,"order_hint":0,"render_and_frame_size_different":0,"allow_intrabc":0,"disable_frame_end_update_cdf":0,"uniform_tile_spacing_flag":1,"base_q_idx":80,"delta_q_y_dc.delta_coded":0,"delta_q_u_dc.delta_coded":0,"delta_q_u_ac.delta_coded":0,"using_qmatrix":0,"segmentation_enabled":0,"delta_q_present":0,"loop_filter_level":[4,4,10,4],"loop_filter_sharpness":0,"loop_filter_delta_enabled":1,"loop_filter_delta_update":0,"cdef_damping_minus_3":1,"cdef_bits":0,"cdef_y_pri_strength":[0],"cdef_y_sec_strength":[2],"cdef_uv_pri_strength":[11],"cdef_uv_sec_strength":[0],"lr_type":[0,0,0],"tx_mode":2,"reduced_tx_set":0}]}
            """,
            "H4sIAAAAAAAC/+1XfUzVVRg+z3PUSC0+NB2bWNmW62qWmmas0hIBG+WwtGF+pLkUJfETzCmoKDlAiQjN/EAXRIhWuBmppStsK5u6"
                + "0lzpH/KlmWZ+oC4zs+deuN4L3Pz4o8XW3bPfOefHPc/7nPOc8773EojABnjYhTFsigzrC7OMLxSgKfbRFwKbgX6kaYw8H6jwiU4+"
                + "McEHSn3Cr9989N03za3vfv8nfffnblXPu2999+dubefYo1+nXNe71b17X+oV9aqdGvW+9N3KDXtntnmre/uQ5+VDnpem96jhvj0+"
                + "eDQbqpc28qF56XvaOk3v1pf7daoefU/r231P6x41L/0b+d9Y/0b+N719ze38e6InokzUTeafR//m8q/xuGn+efT/m/rj1o9ugBX1"
                + "WO7Cv1l/e6EXok20X9+v79f36/v1/fp+/f+R/ka7xubbeDsdAfjEfG52mq/MGHObCTEdTJjpaz6zx+w5e0ZYbZ+yj9kIO8ie5vtC"
                + "EQuYzZU2m8lMYg02IQcrkIfVmIlRmCBMxhxksZAbuJ4ruIiJTOB0TuMAhgv92FdPjp2pv0SyEjvwIUpRgs2KkoY3kK5nKaYq+my+"
                + "xlEcxiF8joOFp9mWLdibT7A7U2wSz6EvumI6piAMZ81s8RboWYhBOGci0Y7tGYNnAA7lWMbxRR7Do/rVtRs/oDe2ogIHTDnWYofZ"
                + "ZTKxHHvUBgvzNJqDx/md2Wv6SbvGDGayVAax2tTiAvabMvMHJmnV+8wAnWKZ2Wq64X7sNRmYgVmYq1Go1nHI7DO5WIILJlL7jeBD"
                + "PGXGIQnfyu0ZGI8tilSCj7DFbDZZWIzdaqOEeRpNRDi/MR+bGHl10ESwNYPYlYfML7iEUumdwSs4inB0RzetoAvay4E+WIYeQiru"
                + "QShma2eZwuuYjwQWIx+jmY7hiMWrWkMUxuBHHESG1leuNcQjRfvJ1ttizZ+v6IbpXEAjTJIHscIwPsldmu2gg+U66UPiO1GuG7BJ"
                + "51fHXyT2PMVNZypTdPbp4j9/je9gDzpceKmeXcffgGLxs8RP00oW6g4kie2M4OTH1sObP8KLv7Gen+nip9XzU2+BX4wPmvBT/Pzr"
                + "8AuYr9zeyfO2M/uY4eZlE2fiME7/2QzhaEZzM7Zhj2Kuw3ssVKUpsqW2GgEmVBWmnVCkeQ4+oCpxCdN0I5OVOzvRke1004MYyCoc"
                + "UYYewWFlQrqrerzDi8rmkbrDYzEU+aoBd4ufw1bMwHoUYCW2I5gdlPXBDOFfyo8TuIjLCOMLqiPTVE+uYJWqVIr2mY3t7MKRrGYb"
                + "6+AJlHAjz+NLXAXZUusv5zbFd7CMX6jGTWY8J6odzTSu1Xortac9dh2vMpdv8k+2tJtQgyoex2r5cpfew3kvb7eBNlQVK8Cm8mtF"
                + "TOQVOm/pZf7OIhyz+Wxlq3iYfWwLGy+XK3gW9/FBdqK1JVyplbW2S+TxGeVhonYwgyfl2bPsbDvagaywaxhkV/FtPmLb2p9QjaOs"
                + "RQRj5EqA7c8whtg7bLCiBdhkVe1cztL8MnnUwQbbLai273I7a1irvcVyvPRjuBeZmgc963Quzgwu5DLu0JkWau5MuRGnSj5QdXwK"
                + "K+1yzSjmp2zDVLSU4znYjxDeqVF7jmB/fTMcR3/VaodiJ3CqTqAWJ3FK9XGu+kqb66owS8VfrPPIEb4X340azfwNP8tXh7xPkANT"
                + "xJ97DVX6/vHw33LxD3jxz+I0fpWOk5/g4ic24i+7xl/ShB+ouadugZ/bgB/k4p/286/D/xscAE0aABkAAA==",
            "08F158147F8A28C1BD4F0BF51AFC909783201B4533AD35C4E2E5056A0627D675"),
        (
            """
            {"width":33,"height":34,"depth":10,"mono":false,"matrix":2,"frames":[{"apply_grain":1,"grain_seed":31792,"num_y_points":1,"point_y_value":[119],"point_y_scaling":[255],"chroma_scaling_from_luma":1,"grain_scaling_minus_8":3,"ar_coeff_lag":0,"ar_coeffs_cb_plus_128":[154],"ar_coeffs_cr_plus_128":[140],"ar_coeff_shift_minus_6":3,"grain_scale_shift":0,"overlap_flag":1,"clip_to_restricted_range":0,"zero_bit":0,"obu_forbidden_bit":0,"obu_type":2,"obu_extension_flag":0,"obu_has_size_field":1,"obu_reserved_1bit":0,"obu_size":0,"seq_profile":0,"still_picture":0,"reduced_still_picture_header":0,"timing_info_present_flag":0,"initial_display_delay_present_flag":0,"operating_points_cnt_minus_1":0,"operating_point_idc":[0],"seq_level_idx":[0],"frame_width_bits_minus_1":5,"frame_height_bits_minus_1":5,"max_frame_width_minus_1":32,"max_frame_height_minus_1":33,"frame_id_numbers_present_flag":0,"use_128x128_superblock":0,"enable_filter_intra":1,"enable_intra_edge_filter":1,"enable_interintra_compound":0,"enable_masked_compound":1,"enable_warped_motion":1,"enable_dual_filter":0,"enable_order_hint":1,"enable_jnt_comp":0,"enable_ref_frame_mvs":1,"seq_choose_screen_content_tools":1,"seq_choose_integer_mv":1,"order_hint_bits_minus_1":6,"enable_superres":0,"enable_cdef":1,"enable_restoration":1,"high_bitdepth":1,"mono_chrome":0,"color_description_present_flag":0,"color_range":1,"chroma_sample_position":0,"separate_uv_delta_q":0,"film_grain_params_present":1,"trailing_one_bit":1,"trailing_zero_bit":0,"show_existing_frame":0,"frame_type":0,"show_frame":1,"disable_cdf_update":0,"allow_screen_content_tools":1,"force_integer_mv":0,"frame_size_override_flag":0,"order_hint":0,"render_and_frame_size_different":0,"allow_intrabc":0,"disable_frame_end_update_cdf":0,"uniform_tile_spacing_flag":1,"base_q_idx":80,"delta_q_y_dc.delta_coded":0,"delta_q_u_dc.delta_coded":0,"delta_q_u_ac.delta_coded":0,"using_qmatrix":0,"segmentation_enabled":0,"delta_q_present":0,"loop_filter_level":[4,4,0,8],"loop_filter_sharpness":0,"loop_filter_delta_enabled":1,"loop_filter_delta_update":0,"cdef_damping_minus_3":1,"cdef_bits":0,"cdef_y_pri_strength":[11],"cdef_y_sec_strength":[2],"cdef_uv_pri_strength":[11],"cdef_uv_sec_strength":[0],"lr_type":[0,0,0],"tx_mode":2,"reduced_tx_set":0}]}
            """,
            "H4sIAAAAAAAC/+2WC0iVZxjHn///pUlFGhXSlWrdW5EXahBROc1KESKqZdpJxspLeZSSddMurIjFNhbrqJGVZZtMU09CBIuKpJos"
                + "q0EuCLrYxbV1GxRBtevzfec7FxfbbFuDDfnznY/vnP/ze97nfZ7340Qgoo0W0dJWE1S+BFWBvapyVRObeFZ1jhH/CCFOgvJIsZTI"
                + "VbkmLY76hyhP3JKrcku11Eidyiv/NsH90gm+XVzEEo23CP7n56vIU8IBSedCutgdvRCMt9Zg3VuceP89SMh1VCVpTKNXVzECI+CP"
                + "94hP/tz+KoIMF9OZK8tUVnyN1CphDMb8TUIUokIIwU8fwRcbJFhVLAsQanUnXHwxgvt3CG+0u4o8O3ppmyqiEa2E+BfYBx8jdB+i"
                + "ES8JKj/jj7ppEZZKjhJqnW567TVMk0SZrpc/t8eZxucnyi1Zku0QvDbDxWjEwBefKKU6z8V2HS0hajvV2bZy7PUfVNVLjBJmyAyZ"
                + "qdefE3I1OstmWCei3lYMYjFTLCW1i5CphEybcDCEkCTJGv9XCbEOIbmdhCUa30HoIHQQXj6hwpSb7WabSUCO9JYuEoZWc92cMpPM"
                + "FPOQ+7iXO8xHXMvNbIQHbyEVddjJcm7jXLo5lRM4ntVmHVdwDj/FbryPtdiBzfyAhYzjNL5O8AnyTCG/xjCMwlgk4ab0QAE+5ipO"
                + "ZgZ7cwLykYHTaJYPUYmvpEwGowmR6MwEDsJ8JmE2opiGEzgjQzBSfXskXL8bgqvwcDrfZiLi8UwW4KQ6NuIzXJRKSUAjwnADc+lB"
                + "NlMwBzFMxSnNHImBGKyVPJNfZBPe0zf1Frg4gMOxQl2NuIB61KIUhViJo9jEd7mO8zibr3E4n6qjyXbUOY7PA45ZtmM0Z+FMwFHk"
                + "ODao5jGF4/53jkpWsYZeluvspGvHR3G3/kN9jF2mwZQiXCKlilM4kbHcqLs6kkMZzku4jk7a//W8gBQsRo3+Ppb99ekwXlVCnM7M"
                + "twhjJrPYjC3aV6/GZ7BZ9/lN7USDZt3A2+iuvc9X3jua90tTxx94RSfoDseZlfwZtzVvP/7IxWxVThEemmr+pHO7mucZZYp5mJeZ"
                + "zMc6HUv4iNn8gndNFZ/yBsrQycSaHHbmTZ3BSK0vg3f1KsB9U8lq1isjVVfZwO0s4XfoxiNczp7cquu4Zz5hAY+hGMfRl33ZlXfw"
                + "DbrqaVnNW1iOQ8qoUMdRPU+hjlcCjiI8MPsDjj6OoxVUxxrH8b2d5bcOhDD+O45fAfUhCRZIDQAA",
            "223F58E9BE0569641CE3DAC1FD63D1E9122BC3CCA29D5F4715F0A0895718433B"),
        (
            """
            {"width":34,"height":65,"depth":8,"mono":true,"matrix":2,"frames":[{"apply_grain":1,"grain_seed":19944,"num_y_points":11,"point_y_value":[25,72,79,105,115,127,133,190,193,205,248],"point_y_scaling":[255,255,14,0,255,255,179,255,255,89,0],"grain_scaling_minus_8":2,"ar_coeff_lag":2,"ar_coeffs_y_plus_128":[10,22,137,23,199,180,33,63,184,252,38,123],"ar_coeff_shift_minus_6":2,"grain_scale_shift":3,"overlap_flag":1,"clip_to_restricted_range":0,"zero_bit":0,"obu_forbidden_bit":0,"obu_type":2,"obu_extension_flag":0,"obu_has_size_field":1,"obu_reserved_1bit":0,"obu_size":0,"seq_profile":0,"still_picture":0,"reduced_still_picture_header":0,"timing_info_present_flag":0,"initial_display_delay_present_flag":0,"operating_points_cnt_minus_1":0,"operating_point_idc":[0],"seq_level_idx":[0],"frame_width_bits_minus_1":5,"frame_height_bits_minus_1":6,"max_frame_width_minus_1":33,"max_frame_height_minus_1":64,"frame_id_numbers_present_flag":0,"use_128x128_superblock":0,"enable_filter_intra":1,"enable_intra_edge_filter":1,"enable_interintra_compound":0,"enable_masked_compound":1,"enable_warped_motion":1,"enable_dual_filter":0,"enable_order_hint":1,"enable_jnt_comp":0,"enable_ref_frame_mvs":1,"seq_choose_screen_content_tools":1,"seq_choose_integer_mv":1,"order_hint_bits_minus_1":6,"enable_superres":0,"enable_cdef":1,"enable_restoration":1,"high_bitdepth":0,"mono_chrome":1,"color_description_present_flag":0,"color_range":1,"film_grain_params_present":1,"trailing_one_bit":1,"trailing_zero_bit":0,"show_existing_frame":0,"frame_type":0,"show_frame":1,"disable_cdf_update":0,"allow_screen_content_tools":0,"frame_size_override_flag":0,"order_hint":0,"render_and_frame_size_different":0,"disable_frame_end_update_cdf":0,"uniform_tile_spacing_flag":1,"tile_rows_log2":0,"base_q_idx":80,"delta_q_y_dc.delta_coded":0,"using_qmatrix":0,"segmentation_enabled":0,"delta_q_present":0,"loop_filter_level":[0,0],"loop_filter_sharpness":0,"loop_filter_delta_enabled":1,"loop_filter_delta_update":0,"cdef_damping_minus_3":1,"cdef_bits":0,"cdef_y_pri_strength":[0],"cdef_y_sec_strength":[2],"lr_type":[0],"tx_mode":2,"reduced_tx_set":0}]}
            """,
            "H4sIAAAAAAAC/w3Uh3rxCgMA4Hs7XVbboGYIQiL2ihXEiNkasQlSIYoiRql+T7/zX9t/7uF93nZeWZoY+BPEMd7lUdROreuR3zmR"
                + "PQztUH8Su1Op0h/V/M8mmjp2TFZ2FJXC8hpeexLpoPYDrFKZl4PBhMH9AqKWux+xLO5803jrq1YFVLSgedy69VjZRuMcOskDeNil"
                + "U2KVAFMzTvEJ3Bvd0rHiLqxj4JmtgXzan/0DGQ9UrN909KSAgdTbJD1g/Q6NIlDS3YLgySqvHD8cKtfOLUCK9yeZnoQKsYHN5ZjB"
                + "d9wj//Wl/VyoQ/UVjW2ylxIjjmvxg8jrCymNfBDIRp+rNN3TC2uJrVw3JQNokwZoOPXzeDECLWFsV3sFp6DXu++mD7xwviAtjClD"
                + "InTI89Sl5jFJjoZaccN1Sc+2njcouuAkYd1g5uGovWc86q5fJakjA6QGwHPbMGgtaQLlXZPSqbp6Lo19uZD3buMwdhrbuEpahNpW"
                + "AFSXUh2p1GCsiawaI8pN21iC3JeNHXv6U/tC7lov8DNJTcrsLOgwgLGM9sEE8eG5vNA6F5GD7cyJ+40mx+xUcTcZzb4+7gGS8vwG"
                + "8/+4Vuijr3fDv+QtJ1jr7ZKxrst+JXl/px7+Eenmxjv1RmvO5rgI0+1elzJ7pWrFQ7bqQEpZct+SP7C6seUwtXvvP8KGd5E6kAZQ"
                + "Oe4c4xjm1z2buyp7Ph54Hbz+Riy1xCDh+fCCJfKrP0yaGkf7fLA9KcRI3/DFYHKyTh4it3vvBi7WIfLBejf8E9gJATSUwu7FeTTY"
                + "r+drfstl3B0NC9v4NP0BRqWihdpm7vrLHoUDLBgtRlc3FWW8DiG11HQ9GlERZRwtwLJ2Toj2dz7sXcDh5ibFFZZg9l68xxIVdyK1"
                + "qRrEteBTcSY8B3ZoSdH2FxzEhjBekdwNbZS46jL+W78jcoBIfHQccz/GM8nqQrOxHS86LzhMgvooCnHK7CLzosLPDqKAE8Suqn1s"
                + "4LIKt5e9wRFWJV7kkWgceZb2K+3QEqejW6kkknU3+GZ6XLGF6GqhHrZ8j3udMZVOoBHTNHhqlqQ5Rjs9wPy7l6aLrzHzddjtM2ki"
                + "7oubWfzcKCiyLLQ4o+uRb/1V5d96726HXh8pm/+BDOMQJ861hbJja71wTwxiUexgNsAgzYGkEU8dfKaxc2luroSeSmLbhh0GhHH7"
                + "k+1sr6xYIzmnSXuMKjdJw7HboWbWEOlF2YtE19Dlgvh+9xSg86KxUx5Gwxot7tBONRRHGE2RL2ciG02UW4OjrRj/DHquSvdHbPb9"
                + "qO6bfNd//WXhYWf54/F97YInM/j++KxJgyliCLvQufN+Kl4I1ytGo8M34z22DvaUf+COW5Sful4CurU2E4uzUhW877PODcYMA5eF"
                + "08rE3p6jw8mfzgxw6eNhe7A/ii5DTcVf28D3RI2cbM//NT+oJwmZ9/zQZL+WHKdwhUp+JlGij7WqNc3TSbYs29myEUR3SKoOcdWu"
                + "0ybnYITyYJPjg76mSWAmpbvhG1VNk+DQ0h2LWuHyJggO0bmhvt6MgSeL+e8x49OsIlwrltoIcl+7cc+7tXEsqDVE3Ma1sjjTyW8R"
                + "SXNFzZZfw/AToNx0ZoflBvo9EgHtKjqtE4nSa1SI1zJbiTyTRmn+LTqoKTdGMowoN7j6M6VZ9lFp6zc8PxJWPGO6kWXRRK9SeIuY"
                + "ruPBkMuQJBqHeZLl2wCxA6F8zUiKsLvB39Bi40NDhPFWkkZizeqW4KmVNSkWz7V2dOzIheUuw6vJpHd2sokh5jjFeLmbcr9X0RnO"
                + "WQbj2zpOHeIgA011VWE3Uj6adzFbyBbJ2P95zmOR9muugtv/jNr9UT5J2WPQEr/0i6pMMLhDVIDryRkPYQXQkxfqJVA91PMkunbY"
                + "uGHrwm5VyqZHtiWnBJQuwdn3lC5io1HPCIpDtat+91Jie533RCbjwpFx5Nx+VZBDYCnAy657831PE6t6/LieaVFrz0vhAKYrWswq"
                + "Zy9DsG7PT2odbNO+/93JZ7rcfx9qH5uxx8r7VRZYwBllE6FsiVXC8Ivm+cklBPUGuWTGEYVnzm+6/JwfKuZHdNb3cduHZnraSJ6W"
                + "CTIBuBR1swX0djLhLhb4ji59TN1zFclnhofnT0iZQTGVs0WlR07HF7EK9+u+HwnA6R+UG1BDkSzBNav2PaoIMpI5ULYd2zFBDsrS"
                + "JY4av/shndpLGcUG46JswV2ITNot1kPbCJ1eScXhtJvmGtlRTf5pJv2uEnx+I09PRnGuMCl3ln6rWhWtWcVGcBqd3WTeviv2FDXJ"
                + "DVmfQ6P056Ebs5nHOUmmcil5BIvwDkw8JvXIi50SCy9dC13vFHPTjX6lUWUpHmfp5i80zAQrCjD+r/Ibfmrspx6589O3N+tHEuCF"
                + "gIlE22RD1sj9PEhf4nyKMyb+M6RDkb6LCqixl1e7TY928pGOxyng9RPB55amrEg61TssXVcy8OTUvVpsoGucj/Sd3j1V0pC3tsfW"
                + "NTjfReBw0iqS5i2RwVuhjCM/TKfHZl4J9O+oP2TJFOkg7B8BoZcD0n0lJ5hnjGt5ktDU/PAyxgH/+aHFnRcTVo0FSu4JWamdSi0k"
                + "27Il2cj/AXtzdF2iCAAA",
            "1497B1E5825121478F59DC1694AA15663DE0C26D60DA135D0A1CAAD4D6F65251"),
        (
            """
            {"width":34,"height":64,"depth":10,"mono":false,"matrix":2,"frames":[{"apply_grain":1,"grain_seed":63622,"num_y_points":2,"point_y_value":[89,246],"point_y_scaling":[255,0],"chroma_scaling_from_luma":0,"num_cb_points":10,"point_cb_value":[14,23,52,68,103,107,123,148,238,250],"point_cb_scaling":[0,97,255,243,251,8,0,255,108,0],"num_cr_points":3,"point_cr_value":[142,200,244],"point_cr_scaling":[0,27,240],"grain_scaling_minus_8":3,"ar_coeff_lag":3,"ar_coeffs_y_plus_128":[166,98,96,122,146,89,146,105,115,135,102,131,129,137,140,147,97,114,157,104,105,116,127,147],"ar_coeffs_cb_plus_128":[124,163,153,154,151,104,166,93,131,129,132,151,114,161,121,96,138,162,122,135,95,129,114,125,91],"ar_coeffs_cr_plus_128":[145,153,148,95,89,167,89,128,96,113,152,139,94,121,162,106,99,158,113,149,152,164,115,111,110],"ar_coeff_shift_minus_6":3,"grain_scale_shift":1,"cb_mult":60,"cb_luma_mult":185,"cb_offset":323,"cr_mult":65,"cr_luma_mult":202,"cr_offset":377,"overlap_flag":1,"clip_to_restricted_range":0,"obu_forbidden_bit":0,"obu_type":2,"obu_extension_flag":0,"obu_has_size_field":1,"obu_reserved_1bit":0,"obu_size":0,"seq_profile":0,"still_picture":0,"reduced_still_picture_header":0,"timing_info_present_flag":0,"initial_display_delay_present_flag":0,"operating_points_cnt_minus_1":0,"operating_point_idc":[0],"seq_level_idx":[0],"frame_width_bits_minus_1":5,"frame_height_bits_minus_1":5,"max_frame_width_minus_1":33,"max_frame_height_minus_1":63,"frame_id_numbers_present_flag":0,"use_128x128_superblock":0,"enable_filter_intra":1,"enable_intra_edge_filter":1,"enable_interintra_compound":0,"enable_masked_compound":1,"enable_warped_motion":1,"enable_dual_filter":0,"enable_order_hint":1,"enable_jnt_comp":0,"enable_ref_frame_mvs":1,"seq_choose_screen_content_tools":1,"seq_choose_integer_mv":1,"order_hint_bits_minus_1":6,"enable_superres":0,"enable_cdef":1,"enable_restoration":1,"high_bitdepth":1,"mono_chrome":0,"color_description_present_flag":0,"color_range":1,"chroma_sample_position":0,"separate_uv_delta_q":0,"film_grain_params_present":1,"trailing_one_bit":1,"trailing_zero_bit":0,"show_existing_frame":0,"frame_type":0,"show_frame":1,"disable_cdf_update":0,"allow_screen_content_tools":1,"force_integer_mv":0,"frame_size_override_flag":0,"order_hint":0,"render_and_frame_size_different":0,"allow_intrabc":0,"disable_frame_end_update_cdf":0,"uniform_tile_spacing_flag":1,"base_q_idx":80,"delta_q_y_dc.delta_coded":0,"delta_q_u_dc.delta_coded":0,"delta_q_u_ac.delta_coded":0,"using_qmatrix":0,"segmentation_enabled":0,"delta_q_present":0,"loop_filter_level":[5,5,5,8],"loop_filter_sharpness":0,"loop_filter_delta_enabled":1,"loop_filter_delta_update":0,"cdef_damping_minus_3":1,"cdef_bits":0,"cdef_y_pri_strength":[0],"cdef_y_sec_strength":[2],"cdef_uv_pri_strength":[11],"cdef_uv_sec_strength":[2],"lr_type":[0,0,0],"tx_mode":2,"reduced_tx_set":0}]}
            """,
            "H4sIAAAAAAAC/+2XeXTV1RHHZ74jspTNYyuVgqyCR1TAeiiinhrZgwIhBERCwtKwBgirSBFQDipYloS8JO8R1hBW2UIIgoLCwRUC"
                + "glUWsexSW3GptCpL6Pd38x55mHAU4S8PzMl7Ifd7P3dm7tz5/W4lrXSZxcOzqVZkSVJkWbpA5zvbgR3YScvHLlS6TowIKTKfsyNh"
                + "Vi3MhspgSXS2kraKtlrWyK+VUZjPeIQYof9fiRGLWPRAHCpfYnjqCElz3yFC6LskRnd0xyp6EY+GOlvHi98pP5H3ZZNsuLR+KJYi"
                + "ShxXLmQUEgpjaUTGhOvIOOQ+88IYhbOLGEWxeAwvI3FYe90ZPx3L5YzwWCZegRG4inxMloCsd8p8edV9z2KdhSjhe1vECN9bjzGF"
                + "jDzJD1vfY/h/do15jBlBhmfb5RVZIsmOkSHZztuSGaFIvFgaaWoY4y1ZQcbMIGOx06b9DEY7mX2J8bYsJ2PGJT88rU+G/QxGO+5G"
                + "IeNdWcaZhQx/GCNJqv8ko53souXLe/QiKxiLXxYFGV4fbBXGGHQFRjvnx07OW8CcppEQIK1kxkD399UlMGY7ykKZJymSTkKAv1/O"
                + "qBb0on+QsaYYI0DKHpkrcyTVMWbTI09ZmI9WLiNVSRgofclYIzm0tbL2Rwy/TOPMAGdlOMZ8569PhjvGHbT7pKm0lZ5k5HIv18u6"
                + "EhgzXS7THCOTjByu55OR9KSV1JKa0tAxegQZeWTkFGN4mUjnKfHTi0xmJpfr+GQ0PWkptWkN5UFpI90lgbNzaTkl+JHKGWlyTE6Q"
                + "MYeMPKrSZIxj1JU60sgxnpQ+MsDls6R8+BzlOBknyZjLc7yOjGfIaCF3knK/NJPWEsOMJDCzrzjKjxlpYYxTpGyivz4Z6xj1Sfmj"
                + "Y0QzIz2lF60kP9LdMyrE+Ew2k5EqfyWjeZDxELPbSZ4ipYfE8rfijIxgPjzKZ+RsISMl6Ec9MhrTj1YSJV1JeYp5iSblckaADG9f"
                + "jpLi2VE5LDVklNuX1sxoXe5LM2a3IxndaF3JiCrG8DzJ4NyQHSGjButjhESyPurIvdyXlpf8KJkRcDUWmn8kyKjhGDWDDC+WJ1kj"
                + "3V0sJTE8C3/u1whaWzJqyz2MpQ33NlbiJY7RdL4qRk33U1+akNZN+rE6etOTq2PU4Imrzp+75VHOS+Lp7U1WKJaQeU+MQgt/pxsp"
                + "RbZIt8hXcr/+RVN0qo7TERqpbfXqGNmaq6q1dIBmahoZo34BY5Fm6yLaMF3I98undeQvYoQsizacrGth7EYWCdfK2I1hmnTNjN1I"
                + "IuFaGbtxPRge5doZu3GDcYNxg3GD8UsZmZZtS2yg/ZvvvmX5PDyne+2wzbIIe9Q2YwFmI9WmYzJexFKdqQnaWktjJpbiWfTEE3gY"
                + "D+FBTLMRGIAGWKwrdLr20l2ahpfRCx2paIjKKI1hloiPtIlW1Bhto2fkt1qgz+NxNEEHrNGWGqEd1a+HJVEn6Wa+RUbqPv1ehiOg"
                + "0zQSe+VLrYhH9AXdIeW1mm7ke/FNOlFLazzjjcSfcFI66CAtVHSln3l8j0zRd/SsDMZ+3aOP4FMpjWporxn0oEC+k1g+Z6vTn+M6"
                + "HV9rnsZgFbMYwdEV6tMZfI6v1Z16UqugN6ZjKLqhM+rhdsYSp++GKT7XqngKozCInx1QH3WpitcPdJsm048c3aGntTra0c++vDF2"
                + "ouJOp9hDzVydpev0ff1aa6A52qMf+iAGd3O8vlPs4QoryXiXjGqIoGIwkrhOUyrqBRXrdRl9ydN/0tMIRGMknubORHK8rlPsDSqe"
                + "1b/rLXiMfozCaN5rW3C8DhV7+ff1jDmFinTuSnPu2wiuEk9tddyMHlR8RC9XUvEM30m+0x5IwHAMYV6aM6PntRsj+VBXkzGT7xtD"
                + "9Ca8hP54hn70oaIuBFH6nubrUlbeFE3UfnpeV2AKxmMcJjDmejin7bn/0fom37r7SiUpJ2Wwx85bgBU8w5raeBzUJ7SDdmJtbOJt"
                + "oryUpuKYFZjfOlm8NbbnWF2PkxKlr3Pne7KSTUrhP1Sk259ppzCVdfA4KR11E+8pcSRADOftoqWx0h+wN5CKA07RwdVXD7lZVIAC"
                + "p+hsj/A0bGKVhytKUaG4SIXfuvLEbMYWvF5McVE9xhwyWtpreJX2Y8UFvUDFAouySNuI9cgtpjjnFIutoz1hG5CDNcUUZ51imXWg"
                + "Jg+rsbKY4gf1on3F2lu0ref4imKK76kosFVcI8ZyOb7sCorVVHSxdViOJZhH244Z6CVR2hMtUR5L+Oa5CO9bOxssFaSiLMS9aMZd"
                + "TtbtehduQ4Hupz2MYbQR2pv9YjEaoTZ7weuso8r4Axlf8OQ1ZiXGws/qXaXL0JgdJ4ddpSvr7h28x9o6rM0wCU+iJivpeeTZGPxA"
                + "xmk1u8Ua4HcoY1/oNGyjEraMZ22jDeVvPjJutSqWjWQcxxmevMGs1WPsVW2wxXqhst2DMqho5awsO9o3OKV92O0ScJu9xffzfEvA"
                + "RLyGzbgDt8BHT6JxSOOQwe8GGMt6PspqrcCx/TqHJ2YWP1/Tg1qHnsbAp8sZy0l7kfmoSEUme8R03hf8+rHeR0VvvKzP6Xj93Pzs"
                + "GAV6QGeTMY1dLYUnqBYSGcvfdLSOISOLJyefefRrKkeTuc6bLNeB7FI+jo/VQzaf+V2sASp89CNF59GTb7UUe8N8jo+jIpPETI4f"
                + "0A28cSRztY3sRRWoqIIJ9OMUFf2wkIz9ejvyqPCzV/xLy+FRZqEWPMUcrplNxR69jbOS2UNy9JSWZSUMxxg8gMNUJPEOkM4OcCt3"
                + "5SIJa/UYFa3YM5OYsRNUDMEKfUkP6e+Zl4v6pZ5g16mO1lw9kVGcsG1IR5pOJqMWu9Zp9sOj7GZVucoE1l4y/mdf2Ys2V7pIFx3N"
                + "WaWQS18D2IdK7CBv2od2zi7wSRfgPb69Die1DPu9X+fhbT7r5tk/7Fs7S8Umy+Cdsr0OYVSK5YwrC7ust8XqWxz9r/1gb5if98UY"
                + "HcAOeUGXULEYH9goE6mi++1r+4arBXjLjtW+3PHz6uVmKQ7aEGvLnvQbLVSk8wbtKaLZ+xbRj6X41BKtDXsS5AzX2WqzpJ500/7c"
                + "z3O8hfl1CT6xQdZavH/f04+tNl3uYrQDuIqnyKAfB22AtXSKc+yeW22KNJDOOghdcFa9HcjGAetvLZyigOd4q73Ae3yUJjrFQqfY"
                + "b/3sMafw+to2myQN+WwdzHPnKdJ4svdZX4sIUzwnjZixcMXHlnCZYqJTDLmkyApT/B98aqiCgBkAAA==",
            "B2E2A0ECF13A19DE1D75EC025AE22612F9F8C48C193C533CF013EE6C2E335A7C"),
    ];
}
